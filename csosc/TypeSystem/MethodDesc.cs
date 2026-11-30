using System.Collections.Immutable;
using System.Reflection;
using System.Reflection.Metadata;

namespace Csosc.TypeSystem;

/// <summary>
/// A method defined in an assembly's metadata, as a member of its type or of one instantiation
/// of it (List&lt;int&gt;.Add), and for a generic method, maybe instantiated itself
/// (Array.Empty&lt;int&gt;). Signatures have the type and method arguments substituted.
/// </summary>
internal sealed class MethodDesc
{
    private readonly MethodDefinition _definition;
    private MethodSignature<TypeDesc>? _signature;
    private bool? _isIntrinsic;

    /// <summary>A method of the type, not instantiated: use MetadataType.GetMethod, which hands out one per method.</summary>
    public MethodDesc(MetadataType owningType, MethodDefinitionHandle handle)
    {
        OwningType = owningType;
        Handle = handle;
        _definition = owningType.Module.Metadata.GetMethodDefinition(handle);
        Name = owningType.Module.Metadata.GetString(_definition.Name);
        Instantiation = [];
        GenericMethodDefinition = this;
    }

    /// <summary>A generic method instantiated: use TypeSystemContext.GetInstantiatedMethod, which hands out one per instantiation.</summary>
    public MethodDesc(MethodDesc genericMethod, ImmutableArray<TypeDesc> instantiation)
    {
        if (!genericMethod.IsGenericDefinition || instantiation.Length != genericMethod.GenericParameterCount)
            throw new ArgumentException($"{genericMethod} instantiated with {instantiation.Length} type arguments", nameof(instantiation));
        OwningType = genericMethod.OwningType;
        Handle = genericMethod.Handle;
        _definition = genericMethod._definition;
        Name = genericMethod.Name;
        Instantiation = instantiation;
        GenericMethodDefinition = genericMethod;
    }

    public MetadataType OwningType { get; }
    public ModuleDesc Module => OwningType.Module;
    public MethodDefinitionHandle Handle { get; }
    public string Name { get; }
    public MethodAttributes Attributes => _definition.Attributes;
    public MethodImplAttributes ImplAttributes => _definition.ImplAttributes;

    /// <summary>The method's type arguments; empty unless it's an instantiated generic method.</summary>
    public ImmutableArray<TypeDesc> Instantiation { get; }

    /// <summary>For an instantiated generic method, the method it instantiates (on the same type); else itself.</summary>
    public MethodDesc GenericMethodDefinition { get; }

    public int GenericParameterCount => _definition.GetGenericParameters().Count;

    /// <summary>A generic method not instantiated: Array.Empty&lt;T&gt; itself.</summary>
    public bool IsGenericDefinition => GenericParameterCount > 0 && Instantiation.IsEmpty;

    /// <summary>What generic parameters stand for in the method's signature and IL.</summary>
    public GenericContext GenericContext => new(OwningType.Instantiation, Instantiation);

    /// <summary>
    /// Whether the method isn't one that can be compiled as it is: it or its type is generic and
    /// not (fully) instantiated.
    /// </summary>
    public bool ContainsGenericParameters =>
        IsGenericDefinition || OwningType.ContainsGenericParameters || Instantiation.Any(t => t.ContainsGenericParameters);

    /// <summary>
    /// The signature as metadata has it, generic parameters and all (!0, !!0): what references to
    /// the method are matched against.
    /// </summary>
    public MethodSignature<TypeDesc> RawSignature => GenericMethodDefinition == this && OwningType.Definition == OwningType
        ? Signature
        : OwningType.Definition.GetMethod(Handle).Signature;

    /// <summary>The signature, with the type's and the method's type arguments substituted.</summary>
    public MethodSignature<TypeDesc> Signature => _signature ??= DecodeSignature();

    private MethodSignature<TypeDesc> DecodeSignature()
    {
        if (GenericMethodDefinition == this && OwningType.Definition == OwningType)
            return _definition.DecodeSignature(Module.SignatureProvider, null);
        return Module.Context.Instantiate(RawSignature, GenericContext);
    }

    public bool IsStatic => (Attributes & MethodAttributes.Static) != 0;
    public bool IsVirtual => (Attributes & MethodAttributes.Virtual) != 0;
    public bool IsAbstract => (Attributes & MethodAttributes.Abstract) != 0;
    /// <summary>A virtual method no derived type can override (C#'s sealed override).</summary>
    public bool IsFinal => (Attributes & MethodAttributes.Final) != 0;
    public bool IsStaticConstructor => Name == ".cctor" && IsStatic;
    /// <summary>A virtual method that starts a new vtable slot rather than overriding a base class's (C#'s virtual, abstract and new virtual).</summary>
    public bool IsNewSlot => (Attributes & MethodAttributes.VtableLayoutMask) == MethodAttributes.NewSlot;

    /// <summary>[Intrinsic]: csosc implements the method itself, rather than compiling its IL.</summary>
    public bool IsIntrinsic => _isIntrinsic ??= GetCustomAttribute("System.Runtime.CompilerServices", "IntrinsicAttribute") != null;

    /// <summary>
    /// [Csos.Hardware.InlineAssembly(architecture, assembly, constraints)], once for each
    /// architecture the method has: the method is inline assembly, which calls to it become.
    /// Empty for any other method.
    /// </summary>
    public IReadOnlyList<InlineAssembly> InlineAssemblies => _inlineAssemblies ??= ReadInlineAssemblies();

    private IReadOnlyList<InlineAssembly>? _inlineAssemblies;

    private InlineAssembly[] ReadInlineAssemblies()
    {
        var assemblies = Module.GetCustomAttributes(_definition.GetCustomAttributes(), "Csos.Hardware", "InlineAssemblyAttribute")
            .Select(attribute => attribute.FixedArguments)
            .Select(arguments => new InlineAssembly(
                (Csosc.CodeGen.Architecture)Convert.ToInt32(arguments[0].Value), (string)arguments[1].Value!, (string)arguments[2].Value!))
            .ToArray();
        if (assemblies.GroupBy(a => a.Architecture).FirstOrDefault(g => g.Count() > 1) is { } twice)
            throw new CompilationException($"{this} has [InlineAssembly] for {twice.Key} more than once");
        return assemblies;
    }

    /// <summary>
    /// [Csos.Hardware.TargetFeatures(architecture, features)]: the LLVM target features the
    /// method is compiled with on the architecture ("-sse,-sse2"), or null if it has none for it.
    /// </summary>
    public string? TargetFeaturesFor(Csosc.CodeGen.Architecture architecture)
    {
        var features = Module.GetCustomAttributes(_definition.GetCustomAttributes(), "Csos.Hardware", "TargetFeaturesAttribute")
            .Select(attribute => attribute.FixedArguments)
            .Where(arguments => (Csosc.CodeGen.Architecture)Convert.ToInt32(arguments[0].Value) == architecture)
            .Select(arguments => (string)arguments[1].Value!)
            .ToArray();
        if (features.Length > 1)
            throw new CompilationException($"{this} has [TargetFeatures] for {architecture} more than once");
        return features.FirstOrDefault();
    }

    /// <summary>Whether the method is [InlineAssembly], for some architecture.</summary>
    public bool IsInlineAssembly => InlineAssemblies.Count > 0;

    /// <summary>Whether csosc emits calls to the method itself, rather than calling a function: [Intrinsic] or [InlineAssembly].</summary>
    public bool IsImplementedByCompiler => IsIntrinsic || IsInlineAssembly;

    /// <summary>[MethodImpl(MethodImplOptions.NoInlining)]: it stays a function of its own.</summary>
    public bool IsNoInlining => (_definition.ImplAttributes & MethodImplAttributes.NoInlining) != 0;

    /// <summary>[MethodImpl(MethodImplOptions.AggressiveInlining)]</summary>
    public bool IsAggressiveInlining => (_definition.ImplAttributes & MethodImplAttributes.AggressiveInlining) != 0;

    /// <summary>
    /// A method the runtime provides (MethodImplOptions.Runtime): a delegate type's constructor,
    /// Invoke, BeginInvoke and EndInvoke, which C# declares without bodies.
    /// </summary>
    public bool IsRuntimeImplemented => (_definition.ImplAttributes & MethodImplAttributes.CodeTypeMask) == MethodImplAttributes.Runtime;

    /// <summary>False for abstract methods and for ones implemented outside IL (internalcall, pinvoke).</summary>
    public bool HasBody => _definition.RelativeVirtualAddress != 0;

    /// <summary>
    /// For an extern method with [DllImport]: the symbol of the function it stands for (its
    /// EntryPoint, else its name). Null for any other method.
    /// </summary>
    public string? ImportedSymbol
    {
        get
        {
            if ((Attributes & MethodAttributes.PinvokeImpl) == 0)
                return null;
            var import = _definition.GetImport();
            return import.Name.IsNil ? Name : Module.Metadata.GetString(import.Name);
        }
    }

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

    /// <summary>The types of the method body's locals (ldloc 0, 1, ...), with generic parameters substituted.</summary>
    public ImmutableArray<TypeDesc> GetLocalTypes()
    {
        var body = GetBody();
        if (body.LocalSignature.IsNil)
            return [];
        var types = Module.Metadata.GetStandaloneSignature(body.LocalSignature).DecodeLocalSignature(Module.SignatureProvider, null);
        var context = GenericContext;
        return context.IsEmpty ? types : [.. types.Select(t => Module.Context.Instantiate(t, context))];
    }

    /// <summary>The decoded arguments of this method's attribute Namespace.Name, if it has one.</summary>
    public CustomAttributeValue<TypeDesc>? GetCustomAttribute(string ns, string name) =>
        Module.GetCustomAttribute(_definition.GetCustomAttributes(), ns, name);

    public override string ToString()
    {
        string instantiation = Instantiation.IsEmpty ? "" : $"<{string.Join(", ", Instantiation)}>";
        return $"{Signature.ReturnType} {OwningType}.{Name}{instantiation}({string.Join(", ", Signature.ParameterTypes)})";
    }
}

/// <summary>A field defined in an assembly's metadata, as a member of its type or of one instantiation of it.</summary>
internal sealed class FieldDesc
{
    private readonly FieldDefinition _definition;
    private TypeDesc? _fieldType;

    /// <summary>Use MetadataType.GetField, which hands out one per field.</summary>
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

    /// <summary>The type as metadata has it, generic parameters and all: what references to the field are matched against.</summary>
    public TypeDesc RawFieldType => OwningType.Definition == OwningType ? FieldType : OwningType.Definition.GetField(Handle).FieldType;

    /// <summary>The field's type, with its type's type arguments substituted.</summary>
    public TypeDesc FieldType => _fieldType ??= OwningType.Definition == OwningType
        ? _definition.DecodeSignature(Module.SignatureProvider, null)
        : Module.Context.Instantiate(RawFieldType, OwningType.GenericContext);

    public bool IsStatic => (Attributes & FieldAttributes.Static) != 0;

    /// <summary>[Csos.Hardware.ProcessorStatic]: each processor has its own copy, in its block of processor statics.</summary>
    public bool IsProcessorStatic => _isProcessorStatic ??=
        Module.GetCustomAttributes(_definition.GetCustomAttributes(), "Csos.Hardware", "ProcessorStaticAttribute").Any();

    private bool? _isProcessorStatic;

    /// <summary>A const: it has a value in metadata, not storage.</summary>
    public bool IsLiteral => (Attributes & FieldAttributes.Literal) != 0;

    /// <summary>
    /// A const's value (an enum's members are consts), as its raw bits zero-extended to 64; null
    /// for a field that isn't a const, or one of a type other than an integer, char or bool.
    /// </summary>
    public ulong? ConstantBits
    {
        get
        {
            var handle = _definition.GetDefaultValue();
            if (handle.IsNil)
                return null;
            var constant = Module.Metadata.GetConstant(handle);
            var reader = Module.Metadata.GetBlobReader(constant.Value);
            return constant.TypeCode switch
            {
                ConstantTypeCode.Boolean or ConstantTypeCode.Byte or ConstantTypeCode.SByte => reader.ReadByte(),
                ConstantTypeCode.Char or ConstantTypeCode.Int16 or ConstantTypeCode.UInt16 => reader.ReadUInt16(),
                ConstantTypeCode.Int32 or ConstantTypeCode.UInt32 => reader.ReadUInt32(),
                ConstantTypeCode.Int64 or ConstantTypeCode.UInt64 => reader.ReadUInt64(),
                _ => null,
            };
        }
    }

    /// <summary>[FieldOffset(n)] in an explicit layout type, else null.</summary>
    public int? ExplicitOffset => _definition.GetOffset() is var offset and >= 0 ? offset : null;

    /// <summary>A static field whose initial value is data in the assembly (Roslyn's constant arrays), else 0.</summary>
    public int RelativeVirtualAddress => _definition.GetRelativeVirtualAddress();

    public override string ToString() => $"{FieldType} {OwningType}.{Name}";
}

/// <summary>What an [InlineAssembly] method is: LLVM inline assembly and its constraint string, for one architecture.</summary>
internal sealed record InlineAssembly(Csosc.CodeGen.Architecture Architecture, string Assembly, string Constraints);
