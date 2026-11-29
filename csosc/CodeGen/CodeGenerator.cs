using System.Buffers.Binary;
using System.Numerics;
using Csosc.Compilation;
using Csosc.LLVM;
using FieldDesc = Csosc.TypeSystem.FieldDesc;
using MetadataType = Csosc.TypeSystem.MetadataType;
using MethodDesc = Csosc.TypeSystem.MethodDesc;
using TypeDesc = Csosc.TypeSystem.TypeDesc;
using TypeSystemContext = Csosc.TypeSystem.TypeSystemContext;

namespace Csosc.CodeGen;

/// <summary>Turns the reachable part of a program into one LLVM module.</summary>
internal sealed class CodeGenerator
{
    private readonly Dictionary<MethodDesc, Function> _functions = [];
    private readonly Dictionary<FieldDesc, GlobalVariable> _staticFields = [];
    private readonly Dictionary<MetadataType, Function> _staticConstructorChecks = [];

    private readonly Preinitializer _preinitializer;

    private CodeGenerator(TypeSystemContext context, Target target, TypeLowering types, Preinitializer preinitializer)
    {
        Context = context;
        Target = target;
        Types = types;
        _preinitializer = preinitializer;
        Module = new Module { TargetTriple = target.Triple, DataLayout = target.DataLayout };
    }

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
        var parameters = argumentTypes.Select(Types.Parameter);
        if (returnsThroughPointer)
            parameters = parameters.Prepend(LLVMType.Ptr);
        var type = new FunctionType(returnsThroughPointer ? LLVMType.Void : Types.Storage(returnType), [.. parameters]);
        // Exported methods get their symbol; the rest a name that's unique among overloads.
        string name = exportedAs ?? $"{method.OwningType}.{method.Name}({string.Join(", ", method.Signature.ParameterTypes)})";
        if (Module.GetGlobal(name) != null)
            throw new CompilationException($"{method} would be the function {LLVMNames.Format('@', name)}, but another method already is");

        var function = Module.AddFunction(name, type);
        // Everything is in this one module, so only the exports need to be visible outside it.
        function.Linkage = exportedAs == null ? Linkage.Internal : Linkage.External;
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
