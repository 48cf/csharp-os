using System.Collections.Immutable;
using System.Reflection;
using System.Reflection.Metadata;

namespace Csosc.TypeSystem;

/// <summary>A method defined in an assembly's metadata.</summary>
internal sealed class MethodDesc
{
    private readonly MethodDefinition _definition;
    private MethodSignature<TypeDesc>? _signature;
    private bool? _isIntrinsic;

    public MethodDesc(MetadataType owningType, MethodDefinitionHandle handle)
    {
        OwningType = owningType;
        Handle = handle;
        _definition = owningType.Module.Metadata.GetMethodDefinition(handle);
        Name = owningType.Module.Metadata.GetString(_definition.Name);
    }

    public MetadataType OwningType { get; }
    public ModuleDesc Module => OwningType.Module;
    public MethodDefinitionHandle Handle { get; }
    public string Name { get; }
    public MethodAttributes Attributes => _definition.Attributes;
    public MethodImplAttributes ImplAttributes => _definition.ImplAttributes;

    public MethodSignature<TypeDesc> Signature => _signature ??= _definition.DecodeSignature(Module.SignatureProvider, null);

    public bool IsStatic => (Attributes & MethodAttributes.Static) != 0;
    public bool IsVirtual => (Attributes & MethodAttributes.Virtual) != 0;
    public bool IsAbstract => (Attributes & MethodAttributes.Abstract) != 0;
    /// <summary>A virtual method no derived type can override (C#'s sealed override).</summary>
    public bool IsFinal => (Attributes & MethodAttributes.Final) != 0;
    public bool IsStaticConstructor => Name == ".cctor" && IsStatic;
    /// <summary>A virtual method that starts a new vtable slot rather than overriding a base class's (C#'s virtual, abstract and new virtual).</summary>
    public bool IsNewSlot => (Attributes & MethodAttributes.VtableLayoutMask) == MethodAttributes.NewSlot;
    public bool IsGenericDefinition => _definition.GetGenericParameters().Count > 0;

    /// <summary>[Intrinsic]: csosc implements the method itself, rather than compiling its IL.</summary>
    public bool IsIntrinsic => _isIntrinsic ??= GetCustomAttribute("System.Runtime.CompilerServices", "IntrinsicAttribute") != null;

    /// <summary>False for abstract methods and for ones implemented outside IL (internalcall, pinvoke).</summary>
    public bool HasBody => _definition.RelativeVirtualAddress != 0;

    public MethodBodyBlock GetBody() =>
        HasBody ? Module.GetMethodBody(_definition.RelativeVirtualAddress) : throw new InvalidOperationException($"{this} has no body");

    /// <summary>
    /// The arguments as IL numbers them (ldarg 0, 1, ...): for an instance method, `this` comes
    /// first, as a ref to the owning type if that's a value type.
    /// </summary>
    public ImmutableArray<TypeDesc> ArgumentTypes
    {
        get
        {
            if (IsStatic)
                return Signature.ParameterTypes;
            TypeDesc self = OwningType.IsValueType ? Module.Context.GetByRefType(OwningType) : OwningType;
            return Signature.ParameterTypes.Insert(0, self);
        }
    }

    /// <summary>The types of the method body's locals (ldloc 0, 1, ...).</summary>
    public ImmutableArray<TypeDesc> GetLocalTypes()
    {
        var body = GetBody();
        return body.LocalSignature.IsNil
            ? []
            : Module.Metadata.GetStandaloneSignature(body.LocalSignature).DecodeLocalSignature(Module.SignatureProvider, null);
    }

    /// <summary>The decoded arguments of this method's attribute Namespace.Name, if it has one.</summary>
    public CustomAttributeValue<TypeDesc>? GetCustomAttribute(string ns, string name) =>
        Module.GetCustomAttribute(_definition.GetCustomAttributes(), ns, name);

    public override string ToString() =>
        $"{Signature.ReturnType} {OwningType}.{Name}({string.Join(", ", Signature.ParameterTypes)})";
}

/// <summary>A field defined in an assembly's metadata.</summary>
internal sealed class FieldDesc
{
    private readonly FieldDefinition _definition;
    private TypeDesc? _fieldType;

    public FieldDesc(MetadataType owningType, FieldDefinitionHandle handle)
    {
        OwningType = owningType;
        Handle = handle;
        _definition = owningType.Module.Metadata.GetFieldDefinition(handle);
        Name = owningType.Module.Metadata.GetString(_definition.Name);
    }

    public MetadataType OwningType { get; }
    public ModuleDesc Module => OwningType.Module;
    public FieldDefinitionHandle Handle { get; }
    public string Name { get; }
    public FieldAttributes Attributes => _definition.Attributes;
    public TypeDesc FieldType => _fieldType ??= _definition.DecodeSignature(Module.SignatureProvider, null);
    public bool IsStatic => (Attributes & FieldAttributes.Static) != 0;
    /// <summary>A const: it has a value in metadata, not storage.</summary>
    public bool IsLiteral => (Attributes & FieldAttributes.Literal) != 0;

    /// <summary>[FieldOffset(n)] in an explicit layout type, else null.</summary>
    public int? ExplicitOffset => _definition.GetOffset() is var offset and >= 0 ? offset : null;

    /// <summary>A static field whose initial value is data in the assembly (Roslyn's constant arrays), else 0.</summary>
    public int RelativeVirtualAddress => _definition.GetRelativeVirtualAddress();

    public override string ToString() => $"{FieldType} {OwningType}.{Name}";
}
