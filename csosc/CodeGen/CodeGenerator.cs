using System.Buffers.Binary;
using System.Numerics;
using System.Text;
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
internal sealed partial class CodeGenerator
{
    private readonly Dictionary<MethodDesc, Function> _functions = [];
    private readonly Dictionary<FieldDesc, GlobalVariable> _staticFields = [];
    private readonly Dictionary<MetadataType, Function> _staticConstructorChecks = [];
    private readonly Dictionary<TypeDesc, GlobalVariable> _typeInfos = [];
    private readonly Dictionary<string, GlobalVariable> _stringLiterals = [];
    private readonly Dictionary<MethodDesc, Function> _unboxingStubs = [];

    /// <summary>Where a TypeInfo's vtable starts (Csos.Runtime.TypeInfo's size).</summary>
    public const int TypeInfoVTableOffset = 64;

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
        generator._processorStatics = ProcessorStaticLayout.Compute(reachability.Fields, analysis.Types);
        _ = generator.BootBlock;
        var symbols = analysis.Exports.ToDictionary(e => e.Method, e => e.Symbol);
        // Declare every function first, so calls can refer to functions not compiled yet. Imports
        // go last: one may be a function an export defines.
        foreach (var reached in reachability.Methods.Where(r => r.Method.ImportedSymbol == null))
            generator.Declare(reached.Method, symbols.GetValueOrDefault(reached.Method));
        foreach (var reached in reachability.Methods.Where(r => r.Method.ImportedSymbol != null))
            generator.DeclareImport(reached.Method);
        foreach (var reached in reachability.Methods.Where(r => r.Method.HasBody))
            new MethodCompiler(generator, reached.Method, generator._functions[reached.Method]).Compile();
        foreach (var reached in reachability.Methods.Where(r => IsDelegateInvoke(r.Method)))
            generator.CompileDelegateInvoke(reached.Method, generator._functions[reached.Method]);
        generator.DefineStaticRoots();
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
    /// type has none. Each such type has a state word, which the runtime's
    /// StaticConstructors.Run keeps: once the constructor has run, it's Ran (1), and the check
    /// does nothing but read it (with acquire ordering, so the statics the constructor wrote are
    /// there); otherwise the check calls Run, which runs the constructor once, however many
    /// threads race to it.
    /// </summary>
    public Function? GetStaticConstructorCheck(MetadataType type)
    {
        if (type.StaticConstructor is not { } constructor || _preinitializer.IsPreinitialized(type))
            return null;
        if (_staticConstructorChecks.TryGetValue(type, out var check))
            return check;

        var state = Module.AddGlobalVariable($"{type}.<cctor state>", LLVMType.I64);
        state.Linkage = Linkage.Internal;
        state.Initializer = new ConstantZero(LLVMType.I64);

        check = Module.AddFunction($"{type}.<run cctor>", new FunctionType(LLVMType.Void, []));
        check.Linkage = Linkage.Internal;
        AddFunctionAttributes(check);
        var entry = check.AppendBlock("entry");
        var run = check.AppendBlock("run");
        var done = check.AppendBlock("done");
        var builder = new IRBuilder();
        builder.PositionAtEnd(entry);
        var current = builder.Load(LLVMType.I64, state, ordering: AtomicOrdering.Acquire);
        var hasRun = builder.ICmp(IntPredicate.Eq, current, ConstantInt.Get(LLVMType.I64, 1));
        builder.CondBr(hasRun, done, run);
        builder.PositionAtEnd(run);
        builder.Call(GetFunction(Runtime.RunStaticConstructor($"the static constructor of {type}")), [state, GetFunction(constructor)]);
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

        // The class whose vtable and interfaces the type has (none for an interface), and what
        // goes in the TypeInfo's fields.
        MetadataType? vtableClass;
        Constant baseType;
        int baseSize, componentSize, flags;
        Constant elementType = new ConstantNull(LLVMType.Ptr);
        switch (type)
        {
            case MetadataType { IsInterface: true }:
                vtableClass = null;
                baseType = new ConstantNull(LLVMType.Ptr);
                (baseSize, componentSize, flags) = (0, 0, 4);
                break;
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

        // The base type's TypeInfo names it with a string literal, whose TypeInfo (String's) may
        // be this one, made meanwhile.
        if (_typeInfos.TryGetValue(type, out info))
            return info;

        var slots = vtableClass == null ? [] : VirtualMethods.Slots(vtableClass);
        var vtableType = new ArrayType(LLVMType.Ptr, slots.Count);
        var structType = new StructType([
            LLVMType.Ptr, LLVMType.I32, LLVMType.I16, LLVMType.I16, LLVMType.I32, LLVMType.I32, LLVMType.Ptr, LLVMType.Ptr, LLVMType.Ptr, LLVMType.Ptr, LLVMType.Ptr, vtableType]);
        info = Module.AddGlobalVariable($"{type}.<TypeInfo>", structType);
        info.Linkage = Linkage.Internal;
        info.IsConstant = true;
        info.Alignment = Types.PointerSize;
        _typeInfos[type] = info;

        // A slot gets its method for this type only if the method was found reachable (it's called virtually).
        bool boxed = vtableClass is { IsValueType: true };
        var vtable = slots.Select(slot => MethodPointer(vtableClass != null ? VirtualMethods.FindImplementation(vtableClass, slot) : null, boxed));
        var interfaces = vtableClass == null ? [] : VirtualMethods.AllInterfaces(vtableClass);
        info.Initializer = new ConstantStruct(structType, [
            baseType,
            ConstantInt.Get(LLVMType.I32, baseSize),
            ConstantInt.Get(LLVMType.I16, componentSize),
            ConstantInt.Get(LLVMType.I16, flags),
            ConstantInt.Get(LLVMType.I32, slots.Count),
            ConstantInt.Get(LLVMType.I32, interfaces.Count),
            elementType,
            InterfaceMap(type, vtableClass, interfaces),
            GCInfo(type),
            GetStringLiteral(RuntimeTypeName(type)),
            EnumInfo(type),
            new ConstantArray(LLVMType.Ptr, [.. vtable]),
        ]);
        return info;
    }

    /// <summary>
    /// The type's interface map: for each interface, its TypeInfo and the table of the type's
    /// methods for its slots. Null if it implements none.
    /// </summary>
    private Constant InterfaceMap(TypeDesc type, MetadataType? implementingClass, IReadOnlyList<MetadataType> interfaces)
    {
        if (implementingClass == null || interfaces.Count == 0)
            return new ConstantNull(LLVMType.Ptr);

        bool boxed = implementingClass.IsValueType;
        var entryType = new StructType([LLVMType.Ptr, LLVMType.Ptr]);
        var entries = interfaces.Select(interfaceType =>
        {
            var methods = VirtualMethods.InterfaceSlots(interfaceType)
                .Select(slot => MethodPointer(VirtualMethods.FindInterfaceImplementation(implementingClass, slot), boxed));
            var table = Module.AddGlobalVariable($"{type}.<{interfaceType} methods>", new ArrayType(LLVMType.Ptr, VirtualMethods.InterfaceSlots(interfaceType).Count));
            table.Linkage = Linkage.Internal;
            table.IsConstant = true;
            table.Initializer = new ConstantArray(LLVMType.Ptr, [.. methods]);
            return (Constant)new ConstantStruct(entryType, [GetTypeInfo(interfaceType), table]);
        }).ToList();

        var map = Module.AddGlobalVariable($"{type}.<interfaces>", new ArrayType(entryType, entries.Count));
        map.Linkage = Linkage.Internal;
        map.IsConstant = true;
        map.Alignment = Types.PointerSize;
        map.Initializer = new ConstantArray(entryType, [.. entries]);
        return map;
    }

    /// <summary>
    /// The type's name as .NET's Type.ToString() has it: namespace and name, nested types after
    /// a +, type arguments in brackets: System.Collections.Generic.List`1[System.Int32].
    /// </summary>
    public static string RuntimeTypeName(TypeDesc type) => type switch
    {
        TSArrayType array => RuntimeTypeName(array.ElementType) + (array.IsSzArray ? "[]" : $"[{new string(',', array.Rank - 1)}]"),
        Csosc.TypeSystem.PointerType pointer => RuntimeTypeName(pointer.ElementType) + "*",
        Csosc.TypeSystem.ByRefType byRef => RuntimeTypeName(byRef.ElementType) + "&",
        MetadataType metadata => (metadata.Definition.ContainingType is { } outer
                ? RuntimeTypeName(outer) + "+"
                : metadata.Namespace.Length > 0 ? metadata.Namespace + "." : "")
            + metadata.Name
            + (metadata.Instantiation.IsEmpty ? "" : $"[{string.Join(",", metadata.Instantiation.Select(RuntimeTypeName))}]"),
        _ => type.ToString(),
    };

    /// <summary>
    /// For an enum, its members (an EnumInfo: their values and names, in declaration order), for
    /// Enum.ToString; null for any other type.
    /// </summary>
    private Constant EnumInfo(TypeDesc type)
    {
        if (type is not MetadataType { IsEnum: true } enumType)
            return new ConstantNull(LLVMType.Ptr);
        var underlying = enumType.Fields.First(f => !f.IsStatic).FieldType;
        var members = enumType.Fields.Where(f => f.IsStatic && f.IsLiteral && f.ConstantBits != null).ToList();
        bool signed = Context.GetPrimitiveTypeCode(underlying) is System.Reflection.Metadata.PrimitiveTypeCode.SByte
            or System.Reflection.Metadata.PrimitiveTypeCode.Int16 or System.Reflection.Metadata.PrimitiveTypeCode.Int32
            or System.Reflection.Metadata.PrimitiveTypeCode.Int64;
        bool flags = enumType.GetCustomAttribute("System", "FlagsAttribute") != null;

        var values = Module.AddGlobalVariable($"{type}.<enum values>", new ArrayType(LLVMType.I64, members.Count));
        values.Linkage = Linkage.Internal;
        values.IsConstant = true;
        values.Alignment = 8;
        values.Initializer = new ConstantArray(LLVMType.I64, [.. members.Select(m => (Constant)ConstantInt.Get(LLVMType.I64, new BigInteger(m.ConstantBits!.Value)))]);
        var names = Module.AddGlobalVariable($"{type}.<enum names>", new ArrayType(LLVMType.Ptr, members.Count));
        names.Linkage = Linkage.Internal;
        names.IsConstant = true;
        names.Alignment = Types.PointerSize;
        names.Initializer = new ConstantArray(LLVMType.Ptr, [.. members.Select(m => (Constant)GetStringLiteral(m.Name))]);

        // { uint count; ushort size; byte signed; byte flags; ulong* values; String** names }, as System.Enum reads it.
        var structType = new StructType([LLVMType.I32, LLVMType.I16, LLVMType.I8, LLVMType.I8, LLVMType.Ptr, LLVMType.Ptr]);
        var info = Module.AddGlobalVariable($"{type}.<EnumInfo>", structType);
        info.Linkage = Linkage.Internal;
        info.IsConstant = true;
        info.Alignment = 8;
        info.Initializer = new ConstantStruct(structType, [
            ConstantInt.Get(LLVMType.I32, members.Count), ConstantInt.Get(LLVMType.I16, Types.SizeOf(underlying)),
            ConstantInt.Get(LLVMType.I8, signed ? 1 : 0), ConstantInt.Get(LLVMType.I8, flags ? 1 : 0), values, names]);
        return info;
    }

    /// <summary>
    /// Where the type's objects hold references, for the garbage collector (a
    /// Csos.Runtime.GCInfo): the offsets in an object, then the offsets in each element of an
    /// array. Null if they hold none.
    /// </summary>
    private Constant GCInfo(TypeDesc type)
    {
        var offsets = new List<int>();
        var elementOffsets = new List<int>();
        switch (type)
        {
            case MetadataType { IsInterface: true }:
                break;
            case MetadataType { IsValueType: true } valueType:
                Types.AddReferenceOffsets(valueType, Types.ObjectHeaderSize, offsets);
                break;
            case MetadataType classType:
                foreach (var (field, layout) in Types.GetLayout(classType).Fields.OrderBy(f => f.Value.Offset))
                    Types.AddReferenceOffsets(field.FieldType, layout.Offset, offsets);
                break;
            case TSArrayType array:
                Types.AddReferenceOffsets(array.ElementType, 0, elementOffsets);
                break;
        }
        if (offsets.Count == 0 && elementOffsets.Count == 0)
            return new ConstantNull(LLVMType.Ptr);

        var all = offsets.Concat(elementOffsets).Select(o => (Constant)ConstantInt.Get(LLVMType.I32, o)).ToList();
        var arrayType = new ArrayType(LLVMType.I32, all.Count);
        var structType = new StructType([LLVMType.I32, LLVMType.I32, arrayType]);
        var info = Module.AddGlobalVariable($"{type}.<GCInfo>", structType);
        info.Linkage = Linkage.Internal;
        info.IsConstant = true;
        info.Alignment = 4;
        info.Initializer = new ConstantStruct(structType, [
            ConstantInt.Get(LLVMType.I32, offsets.Count), ConstantInt.Get(LLVMType.I32, elementOffsets.Count), new ConstantArray(LLVMType.I32, [.. all])]);
        return info;
    }

    /// <summary>
    /// A function returning the static roots: a null-terminated array of the addresses of every
    /// static field (or part of a struct one) that holds an object reference, for the garbage
    /// collector. Its body is written once everything else is compiled, when all the static
    /// fields in use are known.
    /// </summary>
    public Function GetStaticRootsFunction()
    {
        if (_staticRoots != null)
            return _staticRoots;
        _staticRoots = Module.AddFunction("<gc static roots>", new FunctionType(LLVMType.Ptr, []));
        _staticRoots.Linkage = Linkage.Internal;
        AddFunctionAttributes(_staticRoots);
        return _staticRoots;
    }

    private Function? _staticRoots;

    private void DefineStaticRoots()
    {
        if (_staticRoots == null)
            return;
        var roots = new List<Constant>();
        foreach (var (field, global) in _staticFields)
        {
            var offsets = new List<int>();
            Types.AddReferenceOffsets(field.FieldType, 0, offsets);
            roots.AddRange(offsets.Select(o => o == 0 ? (Constant)global : new ConstantByteOffset(global, ConstantInt.Get(Types.NativeInt, o))));
        }
        roots.Add(new ConstantNull(LLVMType.Ptr));
        var table = Module.AddGlobalVariable("<gc static roots table>", new ArrayType(LLVMType.Ptr, roots.Count));
        table.Linkage = Linkage.Internal;
        table.IsConstant = true;
        table.Alignment = Types.PointerSize;
        table.Initializer = new ConstantArray(LLVMType.Ptr, [.. roots]);
        var builder = new IRBuilder();
        builder.PositionAtEnd(_staticRoots.AppendBlock());
        builder.Ret(table);
    }

    /// <summary>
    /// What a vtable or interface method table holds for a method: its function if it was found
    /// reachable, else null. In a boxed value type's tables, a value type's method is reached
    /// through a stub that skips the box's header.
    /// </summary>
    private Constant MethodPointer(MethodDesc? method, bool boxed)
    {
        if (method is not { IsAbstract: false } || !_functions.TryGetValue(method, out var function))
            return new ConstantNull(LLVMType.Ptr);
        return boxed && method.OwningType.IsValueType ? GetUnboxingStub(method) : function;
    }

    /// <summary>
    /// A function that calls a value type's instance method on a boxed value: `this` arrives
    /// pointing at the box, and the method wants it pointing at the value, after the header.
    /// </summary>
    public Function GetUnboxingStub(MethodDesc method)
    {
        if (_unboxingStubs.TryGetValue(method, out var stub))
            return stub;

        var target = _functions[method];
        stub = Module.AddFunction(target.Name + ".<unboxing stub>", target.FunctionType);
        stub.Linkage = Linkage.Internal;
        AddFunctionAttributes(stub);
        stub.ReturnAttributes.AddRange(target.ReturnAttributes);
        for (int i = 0; i < target.Arguments.Length; i++)
            stub.Arguments[i].Attributes.AddRange(target.Arguments[i].Attributes);

        var builder = new IRBuilder();
        builder.PositionAtEnd(stub.AppendBlock());
        int self = ReturnsThroughPointer(method) ? 1 : 0;
        var arguments = stub.Arguments.Select(a => (Value)a).ToArray();
        arguments[self] = builder.GetElementPtr(LLVMType.I8, stub.Arguments[self], [ConstantInt.Get(Types.NativeInt, Types.ObjectHeaderSize)]);
        var call = builder.Call(target, [.. arguments]);
        if (call.Type is VoidType)
            builder.RetVoid();
        else
            builder.Ret(call);
        return _unboxingStubs[method] = stub;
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

    /// <summary>
    /// Where an exception's UnwindException is in it: System.Exception's first fields, right
    /// after the object header, where Csos.Runtime expects them.
    /// </summary>
    public int ExceptionHeaderOffset()
    {
        var exceptionType = Context.GetWellKnownType("System", "Exception");
        var fields = Types.GetLayout(exceptionType).Fields;
        int offset = fields.FirstOrDefault(f => f.Key.Name == "_exceptionClass").Value?.Offset
            ?? throw new CompilationException("System.Exception has no _exceptionClass field, which csosc needs");
        if (offset != Types.ObjectHeaderSize)
            throw new CompilationException($"System.Exception's _exceptionClass must come right after the header, at offset {Types.ObjectHeaderSize}, where Csos.Runtime expects it");
        return offset;
    }

    /// <summary>A string literal: a constant System.String object.</summary>
    public GlobalVariable GetStringLiteral(string value)
    {
        if (_stringLiterals.TryGetValue(value, out var literal))
            return literal;
        // String's TypeInfo first: its name is a string literal too, which this one mustn't collide with.
        var stringTypeInfo = GetTypeInfo(Context.GetWellKnownType("System", "String"));
        if (_stringLiterals.TryGetValue(value, out literal))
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
            stringTypeInfo,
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
    public FunctionType SignatureOf(MethodDesc method) => SignatureOf(method.ArgumentTypes, method.Signature.ReturnType);

    /// <summary>The LLVM function type of a function taking and returning values of the types (`this` included in the arguments).</summary>
    public FunctionType SignatureOf(IReadOnlyList<TypeDesc> argumentTypes, TypeDesc returnType)
    {
        var parameters = argumentTypes.Select(Types.Parameter);
        bool returnsThroughPointer = Types.IsStruct(returnType);
        if (returnsThroughPointer)
            parameters = parameters.Prepend(LLVMType.Ptr);
        return new FunctionType(returnsThroughPointer ? LLVMType.Void : Types.Storage(returnType), [.. parameters]);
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
        if (method.IsRuntimeImplemented && !IsDelegateInvoke(method))
            throw new NotSupportedException($"{method}: of the methods of a delegate type, only its constructor and Invoke");
        if (!method.HasBody && !IsDelegateInvoke(method))
            throw new NotSupportedException($"methods without an IL body ({method}), other than [DllImport] and [Intrinsic] ones");

        var argumentTypes = method.ArgumentTypes;
        var returnType = method.Signature.ReturnType;
        bool returnsThroughPointer = ReturnsThroughPointer(method);
        if (exportedAs != null && (returnsThroughPointer || argumentTypes.Any(Types.IsStruct)))
            throw new NotSupportedException($"structs as parameters or the return value of [UnmanagedCallersOnly] methods ({method})");
        var type = SignatureOf(method);
        // Exported methods get their symbol; the rest a name that tells overloads and instantiations apart.
        string name = exportedAs ?? FunctionName(method);
        if (Module.GetGlobal(name) != null)
        {
            if (exportedAs != null)
                throw new CompilationException($"{method} would be the function {LLVMNames.Format('@', name)}, but another method already is");
            // Overloads can become the same once instantiated: Box<T>.Set(T) and Box<T>.Set(int), in Box<int>.
            int suffix = 2;
            while (Module.GetGlobal($"{name}#{suffix}") != null)
                suffix++;
            name = $"{name}#{suffix}";
        }

        var function = Module.AddFunction(name, type);
        // Everything is in this one module, so only the exports need to be visible outside it.
        function.Linkage = exportedAs == null ? Linkage.Internal : Linkage.External;
        AddFunctionAttributes(function);
        if (method.IsNoInlining)
            function.Attributes.Add("noinline");
        else if (method.IsAggressiveInlining)
            function.Attributes.Add("alwaysinline");
        if (method.TargetFeaturesFor(Target.Architecture) is { } features)
        {
            function.Attributes.RemoveAll(a => a.StartsWith("\"target-features\"=", StringComparison.Ordinal));
            function.Attributes.Add(TargetFeaturesAttribute(TargetFeatures(features)!));
        }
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
    /// An extern [DllImport] method: a declaration of the function it names, or, if a method
    /// compiled here is exported under that symbol, that method's function.
    /// </summary>
    private void DeclareImport(MethodDesc method)
    {
        string symbol = method.ImportedSymbol!;
        var argumentTypes = method.ArgumentTypes;
        if (ReturnsThroughPointer(method) || argumentTypes.Any(Types.IsStruct))
            throw new NotSupportedException($"structs as parameters or the return value of [DllImport] methods ({method})");
        var type = SignatureOf(method);
        switch (Module.GetGlobal(symbol))
        {
            case Function existing when existing.FunctionType.Equals(type) && (existing.IsDeclaration || existing.Linkage == Linkage.External):
                _functions[method] = existing;
                return;
            case { } other:
                throw new CompilationException($"{method} imports {LLVMNames.Format('@', symbol)}, but that's {(other is Function f ? $"a {f.FunctionType}" : "a variable")} here");
        }
        var function = Module.AddFunction(symbol, type);
        AddExtension(function.ReturnAttributes, method.Signature.ReturnType);
        for (int i = 0; i < argumentTypes.Length; i++)
            AddExtension(function.Arguments[i].Attributes, argumentTypes[i]);
        _functions[method] = function;
    }

    /// <summary>A delegate type's Invoke, which csosc gives a body.</summary>
    private static bool IsDelegateInvoke(MethodDesc method) => method.IsRuntimeImplemented && method.Name == "Invoke" && !method.IsStatic;

    /// <summary>Type.Method&lt;type arguments&gt;(parameter types): List&lt;int&gt;.Add(int), Array.Empty&lt;string&gt;().</summary>
    private static string FunctionName(MethodDesc method)
    {
        string instantiation = method.Instantiation.IsEmpty ? "" : $"<{string.Join(", ", method.Instantiation)}>";
        return $"{method.OwningType}.{method.Name}{instantiation}({string.Join(", ", method.Signature.ParameterTypes)})";
    }

    /// <summary>
    /// Attributes every compiled function gets:
    /// <list type="bullet">
    /// <item>uwtable: unwind tables, so exceptions can unwind through the function's frames
    /// (asynchronous ones, exact at every instruction, for exceptions from the CPU later).</item>
    /// <item>"no-builtins": LLVM mustn't turn loops into calls to memcpy and the like, which
    /// Csos.Runtime implements with loops (as clang's -ffreestanding does).</item>
    /// <item>noredzone, in an x86-64 kernel: interrupts arrive on the kernel's own stack, so
    /// nothing may live below the stack pointer.</item>
    /// <item>On AArch64, target features that reserve x18, which points at the processor's block
    /// of processor statics (a method's own [TargetFeatures] are added to them).</item>
    /// </list>
    /// </summary>
    private void AddFunctionAttributes(Function function)
    {
        function.Attributes.Add("uwtable");
        function.Attributes.Add("\"no-builtins\"");
        if (Target.IsFreestanding && Target.Architecture == Architecture.X86_64)
            function.Attributes.Add("noredzone");
        if (TargetFeatures(null) is { } features)
            function.Attributes.Add(TargetFeaturesAttribute(features));
    }

    private static string TargetFeaturesAttribute(string features) =>
        $"\"target-features\"=\"{LLVMNames.Escape(Encoding.UTF8.GetBytes(features))}\"";

    /// <summary>
    /// Marks i8 and i16 arguments and returns with how the C ABI expects them widened, so exports
    /// interoperate with C.
    /// </summary>
    /// <summary>
    /// Gives a call to a method of the signature (argument types and return type) the attributes
    /// its definition's parameters and return value have: sret for a struct returned through the
    /// hidden first argument, and the extension of small integers.
    /// </summary>
    public void AddCallSiteAttributes(CallBase call, IReadOnlyList<TypeDesc> argumentTypes, TypeDesc returnType)
    {
        int first = 0;
        if (Types.IsStruct(returnType))
        {
            call.ArgumentAttributes[0].Add($"sret({Types.Storage(returnType)})");
            first = 1;
        }
        else
        {
            AddExtension(call.ReturnAttributes, returnType);
        }
        for (int i = 0; i < argumentTypes.Count; i++)
            AddExtension(call.ArgumentAttributes[first + i], argumentTypes[i]);
    }

    private void AddExtension(List<string> attributes, TypeDesc type)
    {
        switch (Types.Extension(type))
        {
            case Extension.Sign: attributes.Add("signext"); break;
            case Extension.Zero: attributes.Add("zeroext"); break;
        }
    }
}
