using System.Buffers.Binary;
using System.Numerics;
using Csosc.Compilation;
using Csosc.LLVM;
using FieldDesc = Csosc.TypeSystem.FieldDesc;
using MetadataType = Csosc.TypeSystem.MetadataType;
using MethodDesc = Csosc.TypeSystem.MethodDesc;
using TypeDesc = Csosc.TypeSystem.TypeDesc;
using TSArrayType = Csosc.TypeSystem.ArrayType;
using TypeSystemContext = Csosc.TypeSystem.TypeSystemContext;
using VirtualMethods = Csosc.TypeSystem.VirtualMethods;

namespace Csosc.CodeGen;

/// <summary>Turns the reachable part of a program into one LLVM module.</summary>
internal sealed class CodeGenerator
{
    private readonly Dictionary<MethodDesc, Function> _functions = [];
    private readonly Dictionary<FieldDesc, GlobalVariable> _staticFields = [];
    private readonly Dictionary<MetadataType, Function> _staticConstructorChecks = [];
    private readonly Dictionary<TypeDesc, GlobalVariable> _typeInfos = [];
    private readonly Dictionary<string, GlobalVariable> _stringLiterals = [];

    /// <summary>Where a TypeInfo's vtable starts (Csos.Runtime.TypeInfo's size).</summary>
    public const int TypeInfoVTableOffset = 32;

    /// <summary>Csos.Runtime.Arrays' idea of where an array's length is.</summary>
    private const int RuntimeArrayLengthOffset = 8;

    private readonly Preinitializer _preinitializer;

    private CodeGenerator(TypeSystemContext context, Target target, TypeLowering types, Preinitializer preinitializer)
    {
        Context = context;
        Target = target;
        Types = types;
        _preinitializer = preinitializer;
        Module = new Module { TargetTriple = target.Triple, DataLayout = target.DataLayout };
        Runtime = new RuntimeMethods(context);
    }

    public RuntimeMethods Runtime { get; }
    public TypeSystemContext Context { get; }
    public Target Target { get; }
    public TypeLowering Types { get; }
    public Module Module { get; }

    public static Module Generate(TypeSystemContext context, Target target, Analysis analysis)
    {
        var generator = new CodeGenerator(context, target, analysis.Types, analysis.Preinitializer);
        var reachability = analysis.Reachability;
        var symbols = analysis.Exports.ToDictionary(e => e.Method, e => e.Symbol);
        // Declare every function first, so calls can refer to functions not compiled yet.
        foreach (var reached in reachability.Methods)
            generator.Declare(reached.Method, symbols.GetValueOrDefault(reached.Method));
        foreach (var reached in reachability.Methods)
            new MethodCompiler(generator, reached.Method, generator._functions[reached.Method]).Compile();
        return generator.Module;
    }

    public Function GetFunction(MethodDesc method) =>
        _functions.TryGetValue(method, out var function)
            ? function
            : throw new InvalidOperationException($"{method} is called, but the reachability scan didn't find it");

    /// <summary>An LLVM intrinsic (llvm.trap, llvm.fptosi.sat.i32.f64, ...), declared on first use.</summary>
    public Function GetIntrinsic(string name, FunctionType type) =>
        Module.GetGlobal(name) as Function ?? Module.AddFunction(name, type);

    /// <summary>llvm.memcpy: (destination, source, byte count, is volatile).</summary>
    public Function Memcpy => GetIntrinsic($"llvm.memcpy.p0.p0.i{Types.NativeInt.Bits}",
        new FunctionType(LLVMType.Void, [LLVMType.Ptr, LLVMType.Ptr, Types.NativeInt, LLVMType.I1]));

    /// <summary>llvm.memset: (destination, byte, byte count, is volatile).</summary>
    public Function Memset => GetIntrinsic($"llvm.memset.p0.i{Types.NativeInt.Bits}",
        new FunctionType(LLVMType.Void, [LLVMType.Ptr, LLVMType.I8, Types.NativeInt, LLVMType.I1]));

    /// <summary>Whether the method returns a struct, which it does by writing it through a hidden first argument.</summary>
    public bool ReturnsThroughPointer(MethodDesc method) => Types.IsStruct(method.Signature.ReturnType);

    /// <summary>The global variable holding a static field, created on first use.</summary>
    public GlobalVariable GetStaticField(FieldDesc field)
    {
        if (_staticFields.TryGetValue(field, out var global))
            return global;

        var type = Types.Storage(field.FieldType);
        global = Module.AddGlobalVariable($"{field.OwningType}.{field.Name}", type);
        global.Linkage = Linkage.Internal;
        global.Alignment = Types.AlignmentOf(field.FieldType);
        global.Initializer = FromBytes(_preinitializer.InitialValue(field), type);
        return _staticFields[field] = global;
    }

    /// <summary>
    /// The function that runs the type's static constructor if it hasn't run yet, or null if the
    /// type has none. The flag is set before the constructor runs, so a constructor that (directly
    /// or not) uses its own type's statics sees them as they are, as in .NET.
    /// </summary>
    /// <remarks>TODO: not thread-safe; .NET runs a static constructor once even with several threads racing to it.</remarks>
    public Function? GetStaticConstructorCheck(MetadataType type)
    {
        if (type.StaticConstructor is not { } constructor || _preinitializer.IsPreinitialized(type))
            return null;
        if (_staticConstructorChecks.TryGetValue(type, out var check))
            return check;

        var ran = Module.AddGlobalVariable($"{type}.<cctor ran>", LLVMType.I8);
        ran.Linkage = Linkage.Internal;
        ran.Initializer = new ConstantZero(LLVMType.I8);

        check = Module.AddFunction($"{type}.<run cctor>", new FunctionType(LLVMType.Void, []));
        check.Linkage = Linkage.Internal;
        AddFunctionAttributes(check);
        var entry = check.AppendBlock("entry");
        var run = check.AppendBlock("run");
        var done = check.AppendBlock("done");
        var builder = new IRBuilder();
        builder.PositionAtEnd(entry);
        var hasRun = builder.ICmp(IntPredicate.Ne, builder.Load(LLVMType.I8, ran), ConstantInt.Get(LLVMType.I8, 0));
        builder.CondBr(hasRun, done, run);
        builder.PositionAtEnd(run);
        builder.Store(ConstantInt.Get(LLVMType.I8, 1), ran);
        builder.Call(GetFunction(constructor), []);
        builder.Br(done);
        builder.PositionAtEnd(done);
        builder.RetVoid();
        return _staticConstructorChecks[type] = check;
    }

    /// <summary>
    /// The type's TypeInfo (Csos.Runtime.TypeInfo, followed by its vtable), created on first use.
    /// A value type's describes its boxed form; an array type's, arrays of it.
    /// </summary>
    public GlobalVariable GetTypeInfo(TypeDesc type)
    {
        if (_typeInfos.TryGetValue(type, out var info))
            return info;

        // The class whose vtable the type has, and what goes in the TypeInfo's fields.
        MetadataType vtableClass;
        Constant baseType;
        int baseSize, componentSize, flags;
        Constant elementType = new ConstantNull(LLVMType.Ptr);
        switch (type)
        {
            case MetadataType { IsInterface: true }:
                throw new NotSupportedException($"interfaces ({type})");
            case MetadataType metadataType:
                vtableClass = metadataType;
                baseType = VirtualMethods.BaseClass(metadataType) is { } b ? GetTypeInfo(b) : new ConstantNull(LLVMType.Ptr);
                (baseSize, componentSize, flags) = metadataType == Context.GetWellKnownType("System", "String")
                    ? (StringLayout().CharsOffset + 2, 2, 0) // the characters follow, then a terminating '\0'
                    : metadataType.IsValueType
                        ? (Align(Types.ObjectHeaderSize + Types.SizeOf(metadataType), Types.PointerSize), 0, 1)
                        : (Types.GetLayout(metadataType).Size, 0, 0);
                break;
            case TSArrayType { IsSzArray: true } array:
                vtableClass = Context.GetWellKnownType("System", "Array");
                baseType = GetTypeInfo(vtableClass);
                int elementSize = Types.SizeOf(array.ElementType);
                if (elementSize > ushort.MaxValue)
                    throw new NotSupportedException($"arrays of elements over {ushort.MaxValue} bytes ({type})");
                (baseSize, componentSize, flags) = (ArrayLayout().ElementsOffset, elementSize, 2);
                if (array.ElementType is MetadataType or TSArrayType)
                    elementType = GetTypeInfo(array.ElementType);
                break;
            default:
                throw new NotSupportedException($"objects of type {type}");
        }

        var slots = VirtualMethods.Slots(vtableClass);
        var vtableType = new ArrayType(LLVMType.Ptr, slots.Count);
        var structType = new StructType([LLVMType.Ptr, LLVMType.I32, LLVMType.I16, LLVMType.I16, LLVMType.I32, LLVMType.I32, LLVMType.Ptr, vtableType]);
        info = Module.AddGlobalVariable($"{type}.<TypeInfo>", structType);
        info.Linkage = Linkage.Internal;
        info.IsConstant = true;
        info.Alignment = Types.PointerSize;
        _typeInfos[type] = info;

        // A slot gets its method for this type only if the method was found reachable (it's called virtually).
        var vtable = slots.Select(slot =>
            VirtualMethods.FindImplementation(vtableClass, slot) is { IsAbstract: false } implementation && _functions.TryGetValue(implementation, out var function)
                ? (Constant)function
                : new ConstantNull(LLVMType.Ptr));
        info.Initializer = new ConstantStruct(structType, [
            baseType,
            ConstantInt.Get(LLVMType.I32, baseSize),
            ConstantInt.Get(LLVMType.I16, componentSize),
            ConstantInt.Get(LLVMType.I16, flags),
            ConstantInt.Get(LLVMType.I32, slots.Count),
            ConstantInt.Get(LLVMType.I32, 0),
            elementType,
            new ConstantArray(LLVMType.Ptr, [.. vtable]),
        ]);
        return info;
    }

    /// <summary>The offsets of an array's length and first element, as System.Array lays them out.</summary>
    public (int LengthOffset, int ElementsOffset) ArrayLayout()
    {
        var arrayType = Context.GetWellKnownType("System", "Array");
        var layout = Types.GetLayout(arrayType);
        int lengthOffset = layout.Fields.FirstOrDefault(f => f.Key.Name == "_length").Value?.Offset
            ?? throw new CompilationException("System.Array has no _length field, which csosc needs");
        if (lengthOffset != RuntimeArrayLengthOffset)
            throw new CompilationException($"System.Array's _length must come right after the header, at offset {RuntimeArrayLengthOffset}, where Csos.Runtime puts it");
        return (lengthOffset, layout.Size);
    }

    /// <summary>A string literal: a constant System.String object.</summary>
    public GlobalVariable GetStringLiteral(string value)
    {
        if (_stringLiterals.TryGetValue(value, out var literal))
            return literal;

        var (lengthOffset, charsOffset) = StringLayout();
        if (lengthOffset != Types.ObjectHeaderSize || charsOffset != lengthOffset + 4)
            throw new CompilationException($"System.String's fields must be int _length then char _firstChar, right after the header");
        // { TypeInfo*, int length, the characters and a terminating '\0' }, laid out as String is.
        var chars = value.Select(c => (Constant)ConstantInt.Get(LLVMType.I16, c)).Append(ConstantInt.Get(LLVMType.I16, 0));
        var charArray = new ConstantArray(LLVMType.I16, [.. chars]);
        var type = new StructType([LLVMType.Ptr, LLVMType.I32, charArray.Type]);
        literal = Module.AddGlobalVariable($"<string>.{_stringLiterals.Count}", type);
        literal.Linkage = Linkage.Private;
        literal.IsConstant = true;
        literal.Alignment = Types.PointerSize;
        literal.Initializer = new ConstantStruct(type, [
            GetTypeInfo(Context.GetWellKnownType("System", "String")),
            ConstantInt.Get(LLVMType.I32, value.Length),
            charArray,
        ]);
        return _stringLiterals[value] = literal;
    }

    /// <summary>The offsets of System.String's length and first character.</summary>
    private (int LengthOffset, int CharsOffset) StringLayout()
    {
        var stringType = Context.GetWellKnownType("System", "String");
        var fields = Types.GetLayout(stringType).Fields;
        int Offset(string name) => fields.FirstOrDefault(f => f.Key.Name == name).Value?.Offset
            ?? throw new CompilationException($"System.String has no {name} field, which csosc needs");
        return (Offset("_length"), Offset("_firstChar"));
    }

    private static int Align(int value, int alignment) => (value + alignment - 1) / alignment * alignment;

    /// <summary>
    /// The LLVM function type of the method (whether or not it has a body): a struct return
    /// becomes a hidden first pointer argument, struct arguments pointers.
    /// </summary>
    public FunctionType SignatureOf(MethodDesc method)
    {
        var parameters = method.ArgumentTypes.Select(Types.Parameter);
        bool returnsThroughPointer = ReturnsThroughPointer(method);
        if (returnsThroughPointer)
            parameters = parameters.Prepend(LLVMType.Ptr);
        return new FunctionType(returnsThroughPointer ? LLVMType.Void : Types.Storage(method.Signature.ReturnType), [.. parameters]);
    }

    /// <summary>A constant of the LLVM type with the given (little-endian) bytes.</summary>
    private Constant FromBytes(byte[] bytes, LLVMType type)
    {
        if (bytes.All(b => b == 0))
            return new ConstantZero(type);
        return type switch
        {
            ArrayType => new ConstantBytes([.. bytes]),
            IntegerType integer => ConstantInt.Get(integer, new BigInteger(bytes, isUnsigned: true, isBigEndian: false)),
            FloatingPointType { Bits: 32 } single => new ConstantFloat(single, BinaryPrimitives.ReadSingleLittleEndian(bytes)),
            FloatingPointType @double => new ConstantFloat(@double, BinaryPrimitives.ReadDoubleLittleEndian(bytes)),
            PointerType pointer => new ConstantIntToPtr(ConstantInt.Get(Types.NativeInt, BinaryPrimitives.ReadInt64LittleEndian(bytes)), pointer),
            _ => throw new InvalidOperationException($"no constant of type {type} from bytes"),
        };
    }

    private void Declare(MethodDesc method, string? exportedAs)
    {
        if (!method.HasBody)
            throw new NotSupportedException($"methods without an IL body ({method})");

        var argumentTypes = method.ArgumentTypes;
        var returnType = method.Signature.ReturnType;
        bool returnsThroughPointer = ReturnsThroughPointer(method);
        if (exportedAs != null && (returnsThroughPointer || argumentTypes.Any(Types.IsStruct)))
            throw new NotSupportedException($"structs as parameters or the return value of [UnmanagedCallersOnly] methods ({method})");
        var type = SignatureOf(method);
        // Exported methods get their symbol; the rest a name that's unique among overloads.
        string name = exportedAs ?? $"{method.OwningType}.{method.Name}({string.Join(", ", method.Signature.ParameterTypes)})";
        if (Module.GetGlobal(name) != null)
            throw new CompilationException($"{method} would be the function {LLVMNames.Format('@', name)}, but another method already is");

        var function = Module.AddFunction(name, type);
        // Everything is in this one module, so only the exports need to be visible outside it.
        function.Linkage = exportedAs == null ? Linkage.Internal : Linkage.External;
        AddFunctionAttributes(function);
        int first = 0;
        if (returnsThroughPointer)
        {
            function.Arguments[0].Attributes.AddRange([$"sret({Types.Storage(returnType)})", "noalias"]);
            first = 1;
        }
        else
        {
            AddExtension(function.ReturnAttributes, returnType);
        }
        for (int i = 0; i < argumentTypes.Length; i++)
            AddExtension(function.Arguments[first + i].Attributes, argumentTypes[i]);
        _functions[method] = function;
    }

    /// <summary>
    /// Attributes every compiled function gets:
    /// <list type="bullet">
    /// <item>nounwind: nothing throws yet (TODO: drop it once exceptions unwind).</item>
    /// <item>"no-builtins": LLVM mustn't turn loops into calls to memcpy and the like, which
    /// Csos.Runtime implements with loops (as clang's -ffreestanding does).</item>
    /// <item>noredzone, in an x86-64 kernel: interrupts arrive on the kernel's own stack, so
    /// nothing may live below the stack pointer.</item>
    /// </list>
    /// </summary>
    private void AddFunctionAttributes(Function function)
    {
        function.Attributes.Add("nounwind");
        function.Attributes.Add("\"no-builtins\"");
        if (Target.IsFreestanding && Target.Architecture == Architecture.X86_64)
            function.Attributes.Add("noredzone");
    }

    /// <summary>
    /// Marks i8 and i16 arguments and returns with how the C ABI expects them widened, so exports
    /// interoperate with C.
    /// </summary>
    private void AddExtension(List<string> attributes, TypeDesc type)
    {
        switch (Types.Extension(type))
        {
            case Extension.Sign: attributes.Add("signext"); break;
            case Extension.Zero: attributes.Add("zeroext"); break;
        }
    }
}
