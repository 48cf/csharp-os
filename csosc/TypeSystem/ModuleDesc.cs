using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;

namespace Csosc.TypeSystem;

/// <summary>
/// One loaded assembly. It hands out the MetadataType, MethodDesc and FieldDesc for each of its
/// definitions (always the same instance for the same definition) and resolves its references to
/// other assemblies' definitions.
/// </summary>
internal sealed class ModuleDesc : IDisposable
{
    private readonly PEReader _pe;
    private readonly Dictionary<TypeDefinitionHandle, MetadataType> _types = [];
    private readonly Dictionary<MethodDefinitionHandle, MethodDesc> _methods = [];
    private readonly Dictionary<FieldDefinitionHandle, FieldDesc> _fields = [];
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

    public MethodDesc GetMethod(MethodDefinitionHandle handle)
    {
        if (!_methods.TryGetValue(handle, out var method))
            _methods[handle] = method = new MethodDesc(GetType(Metadata.GetMethodDefinition(handle).GetDeclaringType()), handle);
        return method;
    }

    public FieldDesc GetField(FieldDefinitionHandle handle)
    {
        if (!_fields.TryGetValue(handle, out var field))
            _fields[handle] = field = new FieldDesc(GetType(Metadata.GetFieldDefinition(handle).GetDeclaringType()), handle);
        return field;
    }

    /// <summary>A type token: a definition here, a reference to one elsewhere, or a specification (int*, List&lt;int&gt;, ...).</summary>
    public TypeDesc ResolveType(EntityHandle handle) => handle.Kind switch
    {
        HandleKind.TypeDefinition => GetType((TypeDefinitionHandle)handle),
        HandleKind.TypeReference => ResolveTypeReference((TypeReferenceHandle)handle),
        HandleKind.TypeSpecification => Metadata.GetTypeSpecification((TypeSpecificationHandle)handle).DecodeSignature(SignatureProvider, null),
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

    /// <summary>A method token: a definition here, or a reference to one elsewhere.</summary>
    public MethodDesc ResolveMethod(EntityHandle handle)
    {
        switch (handle.Kind)
        {
            case HandleKind.MethodDefinition:
                return GetMethod((MethodDefinitionHandle)handle);
            case HandleKind.MemberReference:
                var reference = Metadata.GetMemberReference((MemberReferenceHandle)handle);
                if (reference.GetKind() != MemberReferenceKind.Method)
                    throw new BadImageFormatException($"{Path}: a field reference where a method was expected");
                var owner = MemberOwner(reference);
                string name = Metadata.GetString(reference.Name);
                var signature = reference.DecodeMethodSignature(SignatureProvider, null);
                return owner.Methods.FirstOrDefault(m => m.Name == name && SignatureEquals(m.Signature, signature))
                    ?? throw new CompilationException($"{Name} calls {signature.ReturnType} {owner}.{name}({string.Join(", ", signature.ParameterTypes)}), which doesn't exist");
            case HandleKind.MethodSpecification:
                throw new NotSupportedException("generic methods");
            default:
                throw new BadImageFormatException($"{Path}: a {handle.Kind} token where a method was expected");
        }
    }

    /// <summary>A field token: a definition here, or a reference to one elsewhere.</summary>
    public FieldDesc ResolveField(EntityHandle handle)
    {
        switch (handle.Kind)
        {
            case HandleKind.FieldDefinition:
                return GetField((FieldDefinitionHandle)handle);
            case HandleKind.MemberReference:
                var reference = Metadata.GetMemberReference((MemberReferenceHandle)handle);
                if (reference.GetKind() != MemberReferenceKind.Field)
                    throw new BadImageFormatException($"{Path}: a method reference where a field was expected");
                var owner = MemberOwner(reference);
                string name = Metadata.GetString(reference.Name);
                var type = reference.DecodeFieldSignature(SignatureProvider, null);
                return owner.Fields.FirstOrDefault(f => f.Name == name && f.FieldType == type)
                    ?? throw new CompilationException($"{Name} uses {type} {owner}.{name}, which doesn't exist");
            default:
                throw new BadImageFormatException($"{Path}: a {handle.Kind} token where a field was expected");
        }
    }

    /// <summary>The decoded arguments of the attribute Namespace.Name in attributes, if it's there.</summary>
    public CustomAttributeValue<TypeDesc>? GetCustomAttribute(CustomAttributeHandleCollection attributes, string ns, string name)
    {
        foreach (var handle in attributes)
        {
            var attribute = Metadata.GetCustomAttribute(handle);
            var constructor = attribute.Constructor;
            TypeDesc type = constructor.Kind == HandleKind.MethodDefinition
                ? GetMethod((MethodDefinitionHandle)constructor).OwningType
                : ResolveType(Metadata.GetMemberReference((MemberReferenceHandle)constructor).Parent);
            if (type is InstantiatedType instantiated)
                type = instantiated.Definition;
            if (type is MetadataType { } t && t.Namespace == ns && t.Name == name)
                return attribute.DecodeValue(SignatureProvider);
        }
        return null;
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

    private MetadataType MemberOwner(MemberReference reference) => reference.Parent.Kind switch
    {
        HandleKind.TypeDefinition or HandleKind.TypeReference => (MetadataType)ResolveType(reference.Parent),
        HandleKind.TypeSpecification => throw new NotSupportedException("members of generic types"),
        var kind => throw new NotSupportedException($"member references whose parent is a {kind}"),
    };

    // Types are interned, so comparing them by reference is comparing them.
    private static bool SignatureEquals(MethodSignature<TypeDesc> a, MethodSignature<TypeDesc> b) =>
        a.Header.RawValue == b.Header.RawValue
        && a.GenericParameterCount == b.GenericParameterCount
        && a.ReturnType == b.ReturnType
        && a.ParameterTypes.SequenceEqual(b.ParameterTypes);
}
