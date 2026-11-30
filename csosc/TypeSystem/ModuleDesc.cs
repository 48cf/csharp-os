using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;

namespace Csosc.TypeSystem;

/// <summary>
/// One loaded assembly. It hands out the MetadataType for each of its type definitions (always
/// the same instance for the same definition), and resolves the tokens in its metadata and IL:
/// references to other assemblies' definitions, and instantiations of generic types and methods.
/// </summary>
internal sealed class ModuleDesc : IDisposable
{
    private readonly PEReader _pe;
    private readonly Dictionary<TypeDefinitionHandle, MetadataType> _types = [];
    private readonly Dictionary<TypeReferenceHandle, MetadataType> _typeReferences = [];
    private Dictionary<(string Namespace, string Name), TypeDefinitionHandle>? _topLevelTypes;

    public ModuleDesc(TypeSystemContext context, string path)
    {
        Context = context;
        Path = path;
        _pe = new PEReader(File.OpenRead(path));
        try
        {
            if (!_pe.HasMetadata || !_pe.GetMetadataReader().IsAssembly)
                throw new CompilationException($"{path}: not a .NET assembly");
            Metadata = _pe.GetMetadataReader();
            Name = Metadata.GetString(Metadata.GetAssemblyDefinition().Name);
        }
        catch (BadImageFormatException e)
        {
            _pe.Dispose();
            throw new CompilationException($"{path}: {e.Message}");
        }
        catch
        {
            _pe.Dispose();
            throw;
        }
        SignatureProvider = new SignatureProvider(this);
    }

    public TypeSystemContext Context { get; }
    public string Path { get; }
    public string Name { get; }
    public MetadataReader Metadata { get; }
    internal SignatureProvider SignatureProvider { get; }

    public MetadataType GetType(TypeDefinitionHandle handle)
    {
        if (!_types.TryGetValue(handle, out var type))
            _types[handle] = type = new MetadataType(this, handle);
        return type;
    }

    /// <summary>The top-level (not nested) type Namespace.Name, if this assembly defines it.</summary>
    public MetadataType? GetType(string ns, string name)
    {
        if (_topLevelTypes == null)
        {
            _topLevelTypes = [];
            foreach (var handle in Metadata.TypeDefinitions)
            {
                var definition = Metadata.GetTypeDefinition(handle);
                if (definition.GetDeclaringType().IsNil)
                    _topLevelTypes[(Metadata.GetString(definition.Namespace), Metadata.GetString(definition.Name))] = handle;
            }
        }
        return _topLevelTypes.TryGetValue((ns, name), out var found) ? GetType(found) : null;
    }

    /// <summary>A method definition: of the type definition (for a generic type, of its uninstantiated form).</summary>
    public MethodDesc GetMethod(MethodDefinitionHandle handle) => GetType(Metadata.GetMethodDefinition(handle).GetDeclaringType()).GetMethod(handle);

    /// <summary>A field definition: of the type definition (for a generic type, of its uninstantiated form).</summary>
    public FieldDesc GetField(FieldDefinitionHandle handle) => GetType(Metadata.GetFieldDefinition(handle).GetDeclaringType()).GetField(handle);

    /// <summary>
    /// A type token: a definition here, a reference to one elsewhere, or a specification (int*,
    /// List&lt;int&gt;, !0, ...), whose generic parameters are substituted from the context:
    /// that of the method whose IL has the token, or of the type whose metadata does.
    /// </summary>
    public TypeDesc ResolveType(EntityHandle handle, GenericContext context = default) => handle.Kind switch
    {
        HandleKind.TypeDefinition => GetType((TypeDefinitionHandle)handle),
        HandleKind.TypeReference => ResolveTypeReference((TypeReferenceHandle)handle),
        HandleKind.TypeSpecification => Context.Instantiate(
            Metadata.GetTypeSpecification((TypeSpecificationHandle)handle).DecodeSignature(SignatureProvider, null), context),
        _ => throw new BadImageFormatException($"{Path}: a {handle.Kind} token where a type was expected"),
    };

    public MetadataType ResolveTypeReference(TypeReferenceHandle handle)
    {
        if (_typeReferences.TryGetValue(handle, out var cached))
            return cached;

        var reference = Metadata.GetTypeReference(handle);
        string ns = Metadata.GetString(reference.Namespace);
        string name = Metadata.GetString(reference.Name);
        string fullName = ns.Length == 0 ? name : ns + "." + name;
        var scope = reference.ResolutionScope;
        MetadataType? type;
        string definer;
        switch (scope.Kind)
        {
            case HandleKind.AssemblyReference:
                var target = Context.GetModule(Metadata.GetString(Metadata.GetAssemblyReference((AssemblyReferenceHandle)scope).Name), this);
                type = target.GetType(ns, name);
                definer = target.Name;
                break;
            case HandleKind.TypeReference:
                var outer = ResolveTypeReference((TypeReferenceHandle)scope);
                type = outer.GetNestedType(name);
                definer = outer.ToString();
                break;
            case HandleKind.ModuleDefinition:
                type = GetType(ns, name);
                definer = Name;
                break;
            default:
                // A ModuleReference (multi-module assemblies) or nil (forwarded through the exported type table).
                throw new NotSupportedException($"{Name}: the reference to {fullName} goes through a {(scope.IsNil ? "type forwarder" : scope.Kind)}");
        }
        if (type == null)
            throw new CompilationException($"{Name} refers to {fullName}, but {definer} doesn't define it");
        _typeReferences[handle] = type;
        return type;
    }

    /// <summary>
    /// A method token: a definition here, a reference to one elsewhere (maybe a member of an
    /// instantiated type, List&lt;int&gt;.Add), or an instantiation of a generic method, with
    /// generic parameters substituted from the context.
    /// </summary>
    public MethodDesc ResolveMethod(EntityHandle handle, GenericContext context = default)
    {
        switch (handle.Kind)
        {
            case HandleKind.MethodDefinition:
                return GetMethod((MethodDefinitionHandle)handle);
            case HandleKind.MemberReference:
                var reference = Metadata.GetMemberReference((MemberReferenceHandle)handle);
                if (reference.GetKind() != MemberReferenceKind.Method)
                    throw new BadImageFormatException($"{Path}: a field reference where a method was expected");
                var owner = MemberOwner(reference, context);
                string name = Metadata.GetString(reference.Name);
                // The reference's signature is in terms of the owner's own generic parameters, as the definition's is.
                var signature = reference.DecodeMethodSignature(SignatureProvider, null);
                return owner.Methods.FirstOrDefault(m => m.Name == name && SignatureEquals(m.RawSignature, signature))
                    ?? throw new CompilationException($"{Name} calls {signature.ReturnType} {owner}.{name}({string.Join(", ", signature.ParameterTypes)}), which doesn't exist");
            case HandleKind.MethodSpecification:
                var specification = Metadata.GetMethodSpecification((MethodSpecificationHandle)handle);
                var genericMethod = ResolveMethod(specification.Method, context);
                var arguments = specification.DecodeSignature(SignatureProvider, null);
                return Context.GetInstantiatedMethod(genericMethod, [.. arguments.Select(a => Context.Instantiate(a, context))]);
            default:
                throw new BadImageFormatException($"{Path}: a {handle.Kind} token where a method was expected");
        }
    }

    /// <summary>A standalone method signature token (calli's), with generic parameters substituted from the context.</summary>
    public MethodSignature<TypeDesc> ResolveStandaloneMethodSignature(EntityHandle handle, GenericContext context = default)
    {
        if (handle.Kind != HandleKind.StandaloneSignature)
            throw new BadImageFormatException($"{Path}: a {handle.Kind} token where a signature was expected");
        var signature = Metadata.GetStandaloneSignature((StandaloneSignatureHandle)handle).DecodeMethodSignature(SignatureProvider, null);
        return context.IsEmpty ? signature : Context.Instantiate(signature, context);
    }

    /// <summary>A field token: a definition here, or a reference to one elsewhere (maybe of an instantiated type).</summary>
    public FieldDesc ResolveField(EntityHandle handle, GenericContext context = default)
    {
        switch (handle.Kind)
        {
            case HandleKind.FieldDefinition:
                return GetField((FieldDefinitionHandle)handle);
            case HandleKind.MemberReference:
                var reference = Metadata.GetMemberReference((MemberReferenceHandle)handle);
                if (reference.GetKind() != MemberReferenceKind.Field)
                    throw new BadImageFormatException($"{Path}: a method reference where a field was expected");
                var owner = MemberOwner(reference, context);
                string name = Metadata.GetString(reference.Name);
                var type = reference.DecodeFieldSignature(SignatureProvider, null);
                return owner.Fields.FirstOrDefault(f => f.Name == name && f.RawFieldType == type)
                    ?? throw new CompilationException($"{Name} uses {type} {owner}.{name}, which doesn't exist");
            default:
                throw new BadImageFormatException($"{Path}: a {handle.Kind} token where a field was expected");
        }
    }

    /// <summary>The decoded arguments of the attribute Namespace.Name in attributes, if it's there.</summary>
    public CustomAttributeValue<TypeDesc>? GetCustomAttribute(CustomAttributeHandleCollection attributes, string ns, string name) =>
        GetCustomAttributes(attributes, ns, name).Select(a => (CustomAttributeValue<TypeDesc>?)a).FirstOrDefault();

    /// <summary>The decoded arguments of each Namespace.Name attribute in attributes (one that's AllowMultiple can be there more than once).</summary>
    public IEnumerable<CustomAttributeValue<TypeDesc>> GetCustomAttributes(CustomAttributeHandleCollection attributes, string ns, string name)
    {
        foreach (var handle in attributes)
        {
            var attribute = Metadata.GetCustomAttribute(handle);
            var constructor = attribute.Constructor;
            TypeDesc type = constructor.Kind == HandleKind.MethodDefinition
                ? GetMethod((MethodDefinitionHandle)constructor).OwningType
                : ResolveType(Metadata.GetMemberReference((MemberReferenceHandle)constructor).Parent);
            if (type is MetadataType { } t && t.Namespace == ns && t.Name == name)
                yield return attribute.DecodeValue(SignatureProvider);
        }
    }

    public MethodBodyBlock GetMethodBody(int relativeVirtualAddress) => _pe.GetMethodBody(relativeVirtualAddress);

    /// <summary>The bytes at an RVA in the assembly's sections (a field's initial data).</summary>
    public byte[] GetData(int relativeVirtualAddress, int length)
    {
        var block = _pe.GetSectionData(relativeVirtualAddress);
        if (block.Length < length)
            throw new BadImageFormatException($"{Path}: {length} bytes at RVA 0x{relativeVirtualAddress:x} run past their section");
        return block.GetContent(0, length).ToArray();
    }

    public void Dispose() => _pe.Dispose();

    public override string ToString() => Name;

    /// <summary>The type a member reference is to a member of: a definition, or an instantiation (List&lt;int&gt;).</summary>
    private MetadataType MemberOwner(MemberReference reference, GenericContext context) => reference.Parent.Kind switch
    {
        HandleKind.TypeDefinition or HandleKind.TypeReference or HandleKind.TypeSpecification => ResolveType(reference.Parent, context) switch
        {
            MetadataType type => type,
            // T[,]'s Get, Set and Address, which the runtime would have to provide.
            var other => throw new NotSupportedException($"methods of {other}"),
        },
        var kind => throw new NotSupportedException($"member references whose parent is a {kind}"),
    };

    // Types are interned, so comparing them by reference is comparing them.
    private static bool SignatureEquals(MethodSignature<TypeDesc> a, MethodSignature<TypeDesc> b) =>
        a.Header.RawValue == b.Header.RawValue
        && a.GenericParameterCount == b.GenericParameterCount
        && a.ReturnType == b.ReturnType
        && a.ParameterTypes.SequenceEqual(b.ParameterTypes);
}
