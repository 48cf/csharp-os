using System.Collections.Immutable;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;

namespace Csosc.TypeSystem;

/// <summary>
/// A class, struct, enum, interface or delegate: as an assembly's metadata defines it, or a
/// generic one instantiated (List&lt;int&gt;). An instantiation has its definition's members,
/// with the type arguments substituted into their signatures.
/// </summary>
internal sealed class MetadataType : TypeDesc
{
    private readonly TypeDefinition _definition;
    private readonly Dictionary<MethodDefinitionHandle, MethodDesc> _methods = [];
    private readonly Dictionary<FieldDefinitionHandle, FieldDesc> _fields = [];
    private TypeDesc? _baseType;
    private bool _baseTypeResolved;
    private IReadOnlyList<MetadataType>? _interfaces;
    private bool? _containsGenericParameters;

    /// <summary>A definition: use ModuleDesc.GetType, which hands out one per definition.</summary>
    public MetadataType(ModuleDesc module, TypeDefinitionHandle handle)
    {
        Module = module;
        Handle = handle;
        _definition = module.Metadata.GetTypeDefinition(handle);
        Namespace = module.Metadata.GetString(_definition.Namespace);
        Name = module.Metadata.GetString(_definition.Name);
        Definition = this;
        Instantiation = [];
    }

    /// <summary>An instantiation: use TypeSystemContext.GetInstantiatedType, which hands out one per instantiation.</summary>
    public MetadataType(MetadataType definition, ImmutableArray<TypeDesc> instantiation)
    {
        if (!definition.IsGenericDefinition || instantiation.Length != definition.GenericParameterCount)
            throw new ArgumentException($"{definition} instantiated with {instantiation.Length} type arguments", nameof(instantiation));
        Module = definition.Module;
        Handle = definition.Handle;
        _definition = definition._definition;
        Namespace = definition.Namespace;
        Name = definition.Name;
        Definition = definition;
        Instantiation = instantiation;
    }

    public ModuleDesc Module { get; }
    public TypeDefinitionHandle Handle { get; }
    public string Namespace { get; }
    /// <summary>The metadata name: generic types end in `N, their number of type parameters.</summary>
    public string Name { get; }
    public TypeAttributes Attributes => _definition.Attributes;

    /// <summary>The generic type definition this is an instantiation of; for a definition, itself.</summary>
    public MetadataType Definition { get; }

    /// <summary>The type arguments; empty for a definition.</summary>
    public ImmutableArray<TypeDesc> Instantiation { get; }

    /// <summary>What !0, !1, ... stand for in the type's members.</summary>
    public GenericContext GenericContext => new(Instantiation, []);

    public int GenericParameterCount => _definition.GetGenericParameters().Count;

    /// <summary>A generic type not instantiated: List&lt;T&gt; itself.</summary>
    public bool IsGenericDefinition => GenericParameterCount > 0 && Instantiation.IsEmpty;

    public override bool ContainsGenericParameters =>
        _containsGenericParameters ??= IsGenericDefinition || Instantiation.Any(t => t.ContainsGenericParameters);

    /// <summary>The definition of the type this one is nested in (for a nested type of a generic type, that's generic too).</summary>
    public MetadataType? ContainingType
    {
        get
        {
            var outer = _definition.GetDeclaringType();
            return outer.IsNil ? null : Module.GetType(outer);
        }
    }

    /// <summary>Null for System.Object, interfaces and &lt;Module&gt;.</summary>
    public TypeDesc? BaseType
    {
        get
        {
            if (!_baseTypeResolved)
            {
                _baseType = _definition.BaseType.IsNil ? null : Module.ResolveType(_definition.BaseType, GenericContext);
                _baseTypeResolved = true;
            }
            return _baseType;
        }
    }

    public bool IsInterface => (Attributes & TypeAttributes.Interface) != 0;
    public bool IsSealed => (Attributes & TypeAttributes.Sealed) != 0;
    /// <summary>An abstract class or an interface: it has no objects of its own.</summary>
    public bool IsAbstract => (Attributes & TypeAttributes.Abstract) != 0;
    public bool IsExplicitLayout => (Attributes & TypeAttributes.LayoutMask) == TypeAttributes.ExplicitLayout;

    /// <summary>
    /// The static constructor may run any time before a static field is first used (C# types
    /// without an explicit static constructor), rather than exactly at first use of the type.
    /// </summary>
    public bool IsBeforeFieldInit => (Attributes & TypeAttributes.BeforeFieldInit) != 0;

    /// <summary>[StructLayout(Pack = ..., Size = ...)]: 0 where not given.</summary>
    public (int PackingSize, int Size) ClassLayout
    {
        get
        {
            var layout = _definition.GetLayout();
            return layout.IsDefault ? (0, 0) : (layout.PackingSize, layout.Size);
        }
    }

    /// <summary>The constructor without parameters, if the type has one.</summary>
    /// <summary>The decoded arguments of this type's attribute Namespace.Name, if it has one.</summary>
    public System.Reflection.Metadata.CustomAttributeValue<TypeDesc>? GetCustomAttribute(string ns, string name) =>
        Module.GetCustomAttribute(_definition.GetCustomAttributes(), ns, name);

    public MethodDesc? DefaultConstructor => Methods.FirstOrDefault(m => m.Name == ".ctor" && !m.IsStatic && m.Signature.ParameterTypes.IsEmpty);

    /// <summary>The static constructor, if the type has one.</summary>
    public MethodDesc? StaticConstructor => Methods.FirstOrDefault(m => m.IsStaticConstructor);

    public bool IsEnum => BaseType == Module.Context.GetWellKnownType("System", "Enum");

    // System.Enum itself derives from System.ValueType, but is a class.
    public bool IsValueType =>
        IsEnum || (BaseType == Module.Context.GetWellKnownType("System", "ValueType") && this != Module.Context.GetWellKnownType("System", "Enum"));

    public IEnumerable<MethodDesc> Methods => _definition.GetMethods().Select(GetMethod);

    public IEnumerable<FieldDesc> Fields => _definition.GetFields().Select(GetField);

    /// <summary>The type's method with the definition handle: of this instantiation, for an instantiated type.</summary>
    public MethodDesc GetMethod(MethodDefinitionHandle handle)
    {
        if (!_methods.TryGetValue(handle, out var method))
        {
            if (Module.Metadata.GetMethodDefinition(handle).GetDeclaringType() != Handle)
                throw new ArgumentException($"{this} doesn't define method 0x{MetadataTokens.GetToken(handle):x8}", nameof(handle));
            _methods[handle] = method = new MethodDesc(this, handle);
        }
        return method;
    }

    /// <summary>The type's field with the definition handle: of this instantiation, for an instantiated type.</summary>
    public FieldDesc GetField(FieldDefinitionHandle handle)
    {
        if (!_fields.TryGetValue(handle, out var field))
        {
            if (Module.Metadata.GetFieldDefinition(handle).GetDeclaringType() != Handle)
                throw new ArgumentException($"{this} doesn't define field 0x{MetadataTokens.GetToken(handle):x8}", nameof(handle));
            _fields[handle] = field = new FieldDesc(this, handle);
        }
        return field;
    }

    /// <summary>The interfaces the type itself declares it implements (for an interface, its base interfaces).</summary>
    public IReadOnlyList<MetadataType> Interfaces => _interfaces ??= [.. _definition.GetInterfaceImplementations().Select(handle =>
        Module.ResolveType(Module.Metadata.GetInterfaceImplementation(handle).Interface, GenericContext) as MetadataType
            ?? throw new BadImageFormatException($"{this} implements something that isn't an interface"))];

    /// <summary>
    /// The type's explicit overrides (MethodImpl rows): which of its methods implements which
    /// interface (or base class) method. C# emits them for explicit interface implementations.
    /// </summary>
    public IEnumerable<(MethodDesc Body, MethodDesc Declaration)> MethodImplementations => _definition.GetMethodImplementations().Select(handle =>
    {
        var implementation = Module.Metadata.GetMethodImplementation(handle);
        // The body is one of this type's own methods: for an instantiation, the instantiation's.
        var body = implementation.MethodBody.Kind == HandleKind.MethodDefinition
            ? GetMethod((MethodDefinitionHandle)implementation.MethodBody)
            : Module.ResolveMethod(implementation.MethodBody, GenericContext);
        return (body, Module.ResolveMethod(implementation.MethodDeclaration, GenericContext));
    });

    public MetadataType? GetNestedType(string name)
    {
        foreach (var handle in _definition.GetNestedTypes())
        {
            if (Module.Metadata.StringComparer.Equals(Module.Metadata.GetTypeDefinition(handle).Name, name))
                return Module.GetType(handle);
        }
        return null;
    }

    /// <summary>
    /// Namespace.Name, with nested types joined by dots (Namespace.Outer.Inner) and type arguments
    /// (or a definition's parameter names) in angle brackets: List&lt;int&gt;, List&lt;T&gt;,
    /// Outer&lt;int&gt;.Inner. The core library's primitive types are their C# keyword (int, not
    /// System.Int32).
    /// </summary>
    public override string ToString()
    {
        if (Module.Context.GetPrimitiveKeyword(this) is { } keyword)
            return keyword;
        var arguments = Instantiation.IsEmpty
            ? _definition.GetGenericParameters().Select(p => Module.Metadata.GetString(Module.Metadata.GetGenericParameter(p).Name)).ToList()
            : Instantiation.Select(t => t.ToString()).ToList();
        return Format(arguments);
    }

    /// <summary>
    /// The type's name, given what its generic parameters are to be shown as. A nested type
    /// repeats its outer types' generic parameters before its own (Outer`1/Inner has one, T);
    /// those go with the outer type's name.
    /// </summary>
    private string Format(List<string> arguments)
    {
        string name = Name;
        int backtick = name.LastIndexOf('`');
        int own = backtick >= 0 && int.TryParse(name.AsSpan(backtick + 1), out int count) ? count : 0;
        if (backtick >= 0 && own > 0)
            name = name[..backtick];
        own = Math.Min(own, arguments.Count);
        string ownArguments = own == 0 ? "" : $"<{string.Join(", ", arguments[^own..])}>";

        if (ContainingType is { } outer)
        {
            int outerCount = arguments.Count - own;
            return outer.Format(outerCount <= outer.GenericParameterCount ? arguments[..outerCount] : []) + "." + name + ownArguments;
        }
        return (Namespace.Length == 0 ? "" : Namespace + ".") + name + ownArguments;
    }
}
