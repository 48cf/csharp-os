using System.Reflection;
using System.Reflection.Metadata;

namespace Csosc.TypeSystem;

/// <summary>A type defined in an assembly's metadata: a class, struct, enum, interface or delegate.</summary>
internal sealed class MetadataType : TypeDesc
{
    private readonly TypeDefinition _definition;
    private TypeDesc? _baseType;
    private bool _baseTypeResolved;

    public MetadataType(ModuleDesc module, TypeDefinitionHandle handle)
    {
        Module = module;
        Handle = handle;
        _definition = module.Metadata.GetTypeDefinition(handle);
        Namespace = module.Metadata.GetString(_definition.Namespace);
        Name = module.Metadata.GetString(_definition.Name);
    }

    public ModuleDesc Module { get; }
    public TypeDefinitionHandle Handle { get; }
    public string Namespace { get; }
    /// <summary>The metadata name: generic types end in `N, their number of type parameters.</summary>
    public string Name { get; }
    public TypeAttributes Attributes => _definition.Attributes;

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
                _baseType = _definition.BaseType.IsNil ? null : Module.ResolveType(_definition.BaseType);
                _baseTypeResolved = true;
            }
            return _baseType;
        }
    }

    public bool IsInterface => (Attributes & TypeAttributes.Interface) != 0;
    public bool IsSealed => (Attributes & TypeAttributes.Sealed) != 0;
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

    /// <summary>The static constructor, if the type has one.</summary>
    public MethodDesc? StaticConstructor => Methods.FirstOrDefault(m => m.IsStaticConstructor);

    public bool IsEnum => BaseType == Module.Context.GetWellKnownType("System", "Enum");

    // System.Enum itself derives from System.ValueType, but is a class.
    public bool IsValueType =>
        IsEnum || (BaseType == Module.Context.GetWellKnownType("System", "ValueType") && this != Module.Context.GetWellKnownType("System", "Enum"));

    public bool IsGenericDefinition => _definition.GetGenericParameters().Count > 0;

    public IEnumerable<MethodDesc> Methods => _definition.GetMethods().Select(Module.GetMethod);

    /// <summary>The interfaces the type itself declares it implements (for an interface, its base interfaces).</summary>
    public IEnumerable<MetadataType> Interfaces => _definition.GetInterfaceImplementations().Select(handle =>
        Module.ResolveType(Module.Metadata.GetInterfaceImplementation(handle).Interface) as MetadataType
            ?? throw new NotSupportedException($"generic interfaces ({this} implements one)"));

    /// <summary>
    /// The type's explicit overrides (MethodImpl rows): which of its methods implements which
    /// interface (or base class) method. C# emits them for explicit interface implementations.
    /// </summary>
    public IEnumerable<(MethodDesc Body, MethodDesc Declaration)> MethodImplementations => _definition.GetMethodImplementations().Select(handle =>
    {
        var implementation = Module.Metadata.GetMethodImplementation(handle);
        return (Module.ResolveMethod(implementation.MethodBody), Module.ResolveMethod(implementation.MethodDeclaration));
    });
    public IEnumerable<FieldDesc> Fields => _definition.GetFields().Select(Module.GetField);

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
    /// Namespace.Name, with nested types joined by dots (Namespace.Outer.Inner); the core
    /// library's primitive types by their C# keyword (int, not System.Int32).
    /// </summary>
    public override string ToString()
    {
        if (Module.Context.GetPrimitiveKeyword(this) is { } keyword)
            return keyword;
        if (ContainingType is { } outer)
            return outer + "." + Name;
        return Namespace.Length == 0 ? Name : Namespace + "." + Name;
    }
}
