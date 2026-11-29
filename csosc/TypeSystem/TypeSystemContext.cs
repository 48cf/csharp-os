using System.Collections.Immutable;
using System.Reflection.Metadata;

namespace Csosc.TypeSystem;

/// <summary>
/// Every assembly in one compilation, and the types in them. Each distinct type has exactly one
/// TypeDesc: definitions through their ModuleDesc, constructed types (pointers, arrays,
/// instantiations, ...) through the Get*Type methods here. Likewise each method: of a type
/// through its MetadataType, an instantiated generic method through GetInstantiatedMethod.
/// </summary>
internal sealed class TypeSystemContext : IDisposable
{
    private static readonly Dictionary<PrimitiveTypeCode, string> s_primitiveNames = new()
    {
        [PrimitiveTypeCode.Void] = "Void",
        [PrimitiveTypeCode.Boolean] = "Boolean",
        [PrimitiveTypeCode.Char] = "Char",
        [PrimitiveTypeCode.SByte] = "SByte",
        [PrimitiveTypeCode.Byte] = "Byte",
        [PrimitiveTypeCode.Int16] = "Int16",
        [PrimitiveTypeCode.UInt16] = "UInt16",
        [PrimitiveTypeCode.Int32] = "Int32",
        [PrimitiveTypeCode.UInt32] = "UInt32",
        [PrimitiveTypeCode.Int64] = "Int64",
        [PrimitiveTypeCode.UInt64] = "UInt64",
        [PrimitiveTypeCode.Single] = "Single",
        [PrimitiveTypeCode.Double] = "Double",
        [PrimitiveTypeCode.IntPtr] = "IntPtr",
        [PrimitiveTypeCode.UIntPtr] = "UIntPtr",
        [PrimitiveTypeCode.String] = "String",
        [PrimitiveTypeCode.Object] = "Object",
        [PrimitiveTypeCode.TypedReference] = "TypedReference",
    };

    private readonly Dictionary<string, ModuleDesc> _modules = new(StringComparer.Ordinal);
    private readonly Dictionary<TypeDesc, PointerType> _pointerTypes = [];
    private readonly Dictionary<TypeDesc, ByRefType> _byRefTypes = [];
    private readonly Dictionary<(TypeDesc, int, bool), ArrayType> _arrayTypes = [];
    private readonly Dictionary<TypeListKey, MetadataType> _instantiatedTypes = [];
    private readonly Dictionary<TypeListKey, MethodDesc> _instantiatedMethods = [];
    private readonly Dictionary<TypeListKey, FunctionPointerType> _functionPointerTypes = [];
    private readonly Dictionary<(GenericParameterKind, int), GenericParameterType> _genericParameters = [];

    public TypeSystemContext(IEnumerable<string> paths)
    {
        try
        {
            foreach (string path in paths)
            {
                var module = new ModuleDesc(this, path);
                if (!_modules.TryAdd(module.Name, module))
                {
                    module.Dispose();
                    throw new CompilationException($"{path}: assembly {module.Name} was already loaded from {_modules[module.Name].Path}");
                }
            }

            // The core library is the assembly that defines System.Object and references nothing.
            var coreLibs = _modules.Values.Where(m => m.Metadata.AssemblyReferences.Count == 0 && m.GetType("System", "Object") != null).ToList();
            CoreLib = coreLibs.Count switch
            {
                1 => coreLibs[0],
                0 => throw new CompilationException("none of the assemblies is a core library (one that defines System.Object and references nothing)"),
                _ => throw new CompilationException($"more than one core library: {string.Join(", ", coreLibs)}"),
            };
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public IEnumerable<ModuleDesc> Modules => _modules.Values;
    public ModuleDesc CoreLib { get; }

    public ModuleDesc GetModule(string name, ModuleDesc referencedBy) =>
        _modules.TryGetValue(name, out var module)
            ? module
            : throw new CompilationException($"{referencedBy.Name} references assembly {name}, which wasn't given to csosc");

    /// <summary>A type the compiler itself depends on, from the core library.</summary>
    public MetadataType GetWellKnownType(string ns, string name) =>
        CoreLib.GetType(ns, name) ?? throw new CompilationException($"{CoreLib.Name} doesn't define {ns}.{name}");

    public MetadataType GetPrimitiveType(PrimitiveTypeCode code) => GetWellKnownType("System", s_primitiveNames[code]);

    /// <summary>The primitive code for a core library type like System.Int32, or null for any other type.</summary>
    public PrimitiveTypeCode? GetPrimitiveTypeCode(TypeDesc type)
    {
        if (type is not MetadataType { Namespace: "System" } t || t.Module != CoreLib || t.ContainingType != null)
            return null;
        foreach (var (code, name) in s_primitiveNames)
        {
            if (name == t.Name)
                return code;
        }
        return null;
    }

    /// <summary>The C# keyword for a core library primitive type (int for System.Int32), or null.</summary>
    public string? GetPrimitiveKeyword(TypeDesc type) => GetPrimitiveTypeCode(type) switch
    {
        PrimitiveTypeCode.Void => "void",
        PrimitiveTypeCode.Boolean => "bool",
        PrimitiveTypeCode.Char => "char",
        PrimitiveTypeCode.SByte => "sbyte",
        PrimitiveTypeCode.Byte => "byte",
        PrimitiveTypeCode.Int16 => "short",
        PrimitiveTypeCode.UInt16 => "ushort",
        PrimitiveTypeCode.Int32 => "int",
        PrimitiveTypeCode.UInt32 => "uint",
        PrimitiveTypeCode.Int64 => "long",
        PrimitiveTypeCode.UInt64 => "ulong",
        PrimitiveTypeCode.Single => "float",
        PrimitiveTypeCode.Double => "double",
        PrimitiveTypeCode.IntPtr => "nint",
        PrimitiveTypeCode.UIntPtr => "nuint",
        PrimitiveTypeCode.String => "string",
        PrimitiveTypeCode.Object => "object",
        _ => null,
    };

    public PointerType GetPointerType(TypeDesc elementType) =>
        GetOrAdd(_pointerTypes, elementType, () => new PointerType(elementType));

    public ByRefType GetByRefType(TypeDesc elementType) =>
        GetOrAdd(_byRefTypes, elementType, () => new ByRefType(elementType));

    public ArrayType GetArrayType(TypeDesc elementType, int rank, bool isSzArray) =>
        GetOrAdd(_arrayTypes, (elementType, rank, isSzArray), () => new ArrayType(elementType, rank, isSzArray));

    /// <summary>A generic type definition instantiated: List&lt;int&gt;.</summary>
    public MetadataType GetInstantiatedType(MetadataType definition, ImmutableArray<TypeDesc> arguments) =>
        GetOrAdd(_instantiatedTypes, new TypeListKey(definition, arguments), () => new MetadataType(definition, arguments));

    /// <summary>A generic method instantiated: Array.Empty&lt;int&gt;.</summary>
    public MethodDesc GetInstantiatedMethod(MethodDesc genericMethod, ImmutableArray<TypeDesc> arguments) =>
        GetOrAdd(_instantiatedMethods, new TypeListKey(genericMethod, arguments), () => new MethodDesc(genericMethod, arguments));

    public FunctionPointerType GetFunctionPointerType(MethodSignature<TypeDesc> signature)
    {
        var key = new TypeListKey(
            (signature.Header.RawValue, signature.GenericParameterCount, signature.RequiredParameterCount),
            signature.ParameterTypes.Insert(0, signature.ReturnType));
        return GetOrAdd(_functionPointerTypes, key, () => new FunctionPointerType(signature));
    }

    public GenericParameterType GetGenericParameter(GenericParameterKind kind, int index) =>
        GetOrAdd(_genericParameters, (kind, index), () => new GenericParameterType(kind, index));

    /// <summary>The type with the generic parameters the context gives arguments for replaced by them.</summary>
    public TypeDesc Instantiate(TypeDesc type, GenericContext context)
    {
        if (context.IsEmpty || !type.ContainsGenericParameters)
            return type;
        return type switch
        {
            GenericParameterType { Kind: GenericParameterKind.Type } parameter => Argument(parameter, context.TypeArguments),
            GenericParameterType parameter => Argument(parameter, context.MethodArguments),
            PointerType pointer => GetPointerType(Instantiate(pointer.ElementType, context)),
            ByRefType byRef => GetByRefType(Instantiate(byRef.ElementType, context)),
            ArrayType array => GetArrayType(Instantiate(array.ElementType, context), array.Rank, array.IsSzArray),
            MetadataType { Instantiation.IsEmpty: false } instantiated =>
                GetInstantiatedType(instantiated.Definition, [.. instantiated.Instantiation.Select(t => Instantiate(t, context))]),
            FunctionPointerType functionPointer => GetFunctionPointerType(Instantiate(functionPointer.Signature, context)),
            // A generic definition, as a type itself: typeof(List<>).
            _ => type,
        };
    }

    /// <summary>The signature with the generic parameters the context gives arguments for replaced by them.</summary>
    public MethodSignature<TypeDesc> Instantiate(MethodSignature<TypeDesc> signature, GenericContext context) =>
        context.IsEmpty
            ? signature
            : new MethodSignature<TypeDesc>(signature.Header, Instantiate(signature.ReturnType, context), signature.RequiredParameterCount,
                signature.GenericParameterCount, [.. signature.ParameterTypes.Select(p => Instantiate(p, context))]);

    private static TypeDesc Argument(GenericParameterType parameter, ImmutableArray<TypeDesc> arguments)
    {
        if (arguments.IsDefaultOrEmpty)
            return parameter;
        return parameter.Index < arguments.Length
            ? arguments[parameter.Index]
            : throw new BadImageFormatException($"generic parameter {parameter}, with only {arguments.Length} type arguments");
    }

    public void Dispose()
    {
        foreach (var module in _modules.Values)
            module.Dispose();
    }

    private static TValue GetOrAdd<TKey, TValue>(Dictionary<TKey, TValue> cache, TKey key, Func<TValue> create) where TKey : notnull
    {
        if (!cache.TryGetValue(key, out var value))
            cache[key] = value = create();
        return value;
    }

    /// <summary>Identifies a constructed type or method by something about it (Head) and a list of types, compared item by item.</summary>
    private readonly record struct TypeListKey(object Head, ImmutableArray<TypeDesc> Types)
    {
        public bool Equals(TypeListKey other) => Head.Equals(other.Head) && Types.SequenceEqual(other.Types);

        public override int GetHashCode()
        {
            var hash = new HashCode();
            hash.Add(Head);
            foreach (var type in Types)
                hash.Add(type);
            return hash.ToHashCode();
        }
    }
}
