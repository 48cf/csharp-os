using System.Numerics;
using System.Reflection.Emit;
using System.Reflection.Metadata.Ecma335;
using Csosc.Compilation;
using Csosc.IL;
using Csosc.LLVM;
using FieldDesc = Csosc.TypeSystem.FieldDesc;
using ILInstruction = Csosc.IL.Instruction;
using MetadataType = Csosc.TypeSystem.MetadataType;
using MethodDesc = Csosc.TypeSystem.MethodDesc;
using TypeDesc = Csosc.TypeSystem.TypeDesc;
using VirtualMethods = Csosc.TypeSystem.VirtualMethods;

namespace Csosc.CodeGen;

/// <summary>
/// Compiles one method's IL into its LLVM function.
/// </summary>
/// <remarks>
/// IL's arguments and locals become stack slots (allocas) in the entry block; LLVM's mem2reg
/// pass turns them into registers. The evaluation stack is tracked at compile time, as LLVM
/// values. Where IL jumps with values still on the stack (c ? a : b leaves one at the join),
/// they pass through spill slots, one per stack depth and type, which mem2reg cleans up too.
///
/// A struct on the stack is a pointer to a temporary copy of it, and struct arguments are
/// passed as pointers to such copies; LLVM's SROA pass takes small ones apart into registers.
///
/// Where .NET throws (null references, division by zero, array bounds, ...), the code checks
/// and calls a throw helper; exceptions unwind as the Itanium C++ ABI says, through landing pads
/// (see MethodCompiler.Exceptions.cs). Finally blocks are compiled once: leave and exception
/// dispatch enter them with where to go on to afterwards, and endfinally switches on that.
/// </remarks>
internal sealed partial class MethodCompiler
{
    private readonly CodeGenerator _generator;
    private readonly TypeLowering _types;
    private readonly MethodDesc _method;
    private readonly Function _function;
    private readonly IRBuilder _builder = new();
    private readonly List<ILInstruction> _il = [];
    private readonly Dictionary<int, int> _indexByOffset = [];
    private readonly HashSet<int> _blockStarts = [];
    private readonly Dictionary<int, ILBlock> _blocks = [];
    private readonly Queue<ILBlock> _worklist = new();
    private readonly Dictionary<(int Depth, LLVMType Type), AllocaInstruction> _spillSlots = [];
    private Value? _returnBuffer;
    private readonly List<StackValue> _stack = [];
    private readonly BasicBlock _entry;
    private TypeDesc[] _argumentTypes = [];
    private TypeDesc[] _localTypes = [];
    // Where each argument lives: an alloca, or for a struct, the caller's copy the argument points to.
    private Value[] _argumentSlots = [];
    private AllocaInstruction[] _localSlots = [];
    private BasicBlock? _trap;
    // Whether the method zeroes its locals (and localloc's memory): C#'s default, unless [SkipLocalsInit].
    private bool _localsInit;
    // The field each ldtoken result stands for.
    private readonly Dictionary<Value, FieldDesc> _tokenFields = [];
    // Set by the volatile. and unaligned. prefixes, for the load or store that follows.
    private bool _volatile;
    private bool _unaligned;
    // Set by the constrained. prefix, for the callvirt that follows.
    private TypeDesc? _constrained;

    public MethodCompiler(CodeGenerator generator, MethodDesc method, Function function)
    {
        _generator = generator;
        _types = generator.Types;
        _method = method;
        _function = function;
        _entry = function.AppendBlock("entry");
    }

    /// <summary>A value on the evaluation stack. Type is the struct's, for a ValueType.</summary>
    private readonly record struct StackValue(Value Value, StackKind Kind, TypeDesc? Type = null);

    /// <summary>A basic block of IL, and the types on the stack when control enters it.</summary>
    private sealed class ILBlock(int offset, BasicBlock block)
    {
        public int Offset { get; } = offset;
        public BasicBlock Block { get; } = block;
        public List<(StackKind Kind, LLVMType Type, TypeDesc? StructType)>? EntryStack { get; set; }
    }

    public void Compile()
    {
        var body = _method.GetBody();

        _argumentTypes = [.. _method.ArgumentTypes];
        _localTypes = [.. _method.GetLocalTypes()];
        int firstArgument = 0;
        if (_generator.ReturnsThroughPointer(_method))
        {
            _returnBuffer = _function.Arguments[0];
            firstArgument = 1;
        }
        _argumentSlots = new Value[_argumentTypes.Length];
        for (int i = 0; i < _argumentTypes.Length; i++)
        {
            var incoming = _function.Arguments[firstArgument + i];
            if (_types.IsStruct(_argumentTypes[i]))
            {
                _argumentSlots[i] = incoming;
            }
            else
            {
                var slot = EntryAlloca(_argumentTypes[i], $"arg{i}");
                _entry.Append(new StoreInstruction(incoming, slot));
                _argumentSlots[i] = slot;
            }
        }
        _localsInit = body.LocalVariablesInitialized;
        _localSlots = new AllocaInstruction[_localTypes.Length];
        for (int i = 0; i < _localTypes.Length; i++)
        {
            var slot = _localSlots[i] = EntryAlloca(_localTypes[i], $"loc{i}");
            if (body.LocalVariablesInitialized)
                ZeroMemory(_entry, slot, _localTypes[i]);
        }

        // A type with an explicit static constructor runs it before its first static method or constructor.
        var owner = _method.OwningType;
        if (!owner.IsBeforeFieldInit && (_method.IsStatic || _method.Name == ".ctor") && !_method.IsStaticConstructor
            && _generator.GetStaticConstructorCheck(owner) is { } check)
            _entry.Append(new CallInstruction(check.FunctionType, check, []));

        _il.AddRange(ILDecoder.Decode(body));
        for (int i = 0; i < _il.Count; i++)
            _indexByOffset[_il[i].Offset] = i;
        FindBlockStarts();
        ReadExceptionRegions(body);
        _thisIsNonNull = ThisIsNonNull();

        var first = Block(0);
        first.EntryStack = [];
        _worklist.Enqueue(first);
        TranslateAll();

        // The entry block gets allocas until everything is translated, so it's terminated last.
        _entry.Append(new BranchInstruction(first.Block));
    }

    private AllocaInstruction EntryAlloca(LLVMType type, string name, int? alignment = null)
    {
        var slot = new AllocaInstruction(type, alignment) { Name = name };
        _entry.Append(slot);
        return slot;
    }

    /// <summary>Stack space for a value of the type, aligned as it needs.</summary>
    private AllocaInstruction EntryAlloca(TypeDesc type, string name) =>
        EntryAlloca(_types.Storage(type), name, _types.IsStruct(type) ? _types.AlignmentOf(type) : null);

    /// <summary>A temporary for a struct value on the evaluation stack.</summary>
    private AllocaInstruction Temporary(TypeDesc structType) => EntryAlloca(structType, "tmp");

    /// <summary>Blocks start at offset 0, at every branch target, and after every instruction that ends one.</summary>
    private void FindBlockStarts()
    {
        _blockStarts.Add(0);
        for (int i = 0; i < _il.Count; i++)
        {
            var instruction = _il[i];
            switch (instruction.Operand)
            {
                case int target when instruction.OpCode.OperandType is OperandType.InlineBrTarget or OperandType.ShortInlineBrTarget:
                    _blockStarts.Add(target);
                    break;
                case int[] targets:
                    _blockStarts.UnionWith(targets);
                    break;
            }
            if (EndsBlock(instruction.OpCode) && i + 1 < _il.Count)
                _blockStarts.Add(_il[i + 1].Offset);
        }
    }

    private static bool EndsBlock(OpCode op) =>
        op.FlowControl is FlowControl.Branch or FlowControl.Cond_Branch or FlowControl.Return or FlowControl.Throw
        || op == OpCodes.Jmp;

    private ILBlock Block(int offset)
    {
        if (!_blocks.TryGetValue(offset, out var block))
        {
            if (!_indexByOffset.ContainsKey(offset))
                throw new BadImageFormatException($"{_method} branches to IL_{offset:x4}, which isn't the start of an instruction");
            _blocks[offset] = block = new ILBlock(offset, _function.AppendBlock($"IL_{offset:x4}"));
        }
        return block;
    }

    private void Translate(ILBlock block)
    {
        _builder.PositionAtEnd(block.Block);
        _stack.Clear();
        for (int depth = 0; depth < block.EntryStack!.Count; depth++)
        {
            var (kind, type, structType) = block.EntryStack[depth];
            _stack.Add(new StackValue(_builder.Load(type, SpillSlot(depth, type)), kind, structType));
        }

        for (int index = _indexByOffset[block.Offset]; ; index++)
        {
            int next = index + 1 < _il.Count ? _il[index + 1].Offset : -1;
            if (TranslateInstruction(_il[index], next))
                return;
            if (next < 0)
                throw new BadImageFormatException($"{_method}'s IL runs off its end");
            if (_blockStarts.Contains(next))
            {
                _builder.Br(Successor(next));
                return;
            }
        }
    }

    /// <summary>
    /// The block at offset, as a target of a jump from the current one: the stack's current
    /// values are stored to the spill slots it loads them from.
    /// </summary>
    private BasicBlock Successor(int offset)
    {
        var block = Block(offset);
        var state = _stack.Select(v => (v.Kind, v.Value.Type, v.Type)).ToList();
        if (block.EntryStack == null)
        {
            block.EntryStack = state;
            _worklist.Enqueue(block);
        }
        else if (!block.EntryStack.SequenceEqual(state))
        {
            // Unmanaged pointers and native ints are interchangeable in IL (C# writes a null
            // pointer as 0 converted to native int): converted to what the block expects.
            if (state.Count != block.EntryStack.Count || !state.Zip(block.EntryStack).All(p => p.First == p.Second || IsPointerOrNativeInt(p.First.Kind) && IsPointerOrNativeInt(p.Second.Kind)))
                throw new NotSupportedException($"IL_{offset:x4} in {_method} is reached with different types on the stack");
            for (int depth = 0; depth < _stack.Count; depth++)
            {
                var (kind, type, _) = block.EntryStack[depth];
                if (_stack[depth].Kind != kind)
                    _stack[depth] = new StackValue(Coerce(_stack[depth], type), kind);
            }
        }
        for (int depth = 0; depth < _stack.Count; depth++)
            _builder.Store(_stack[depth].Value, SpillSlot(depth, _stack[depth].Value.Type));
        return block.Block;
    }

    private static bool IsPointerOrNativeInt(StackKind kind) => kind is StackKind.Ref or StackKind.NativeInt;

    private AllocaInstruction SpillSlot(int depth, LLVMType type)
    {
        if (!_spillSlots.TryGetValue((depth, type), out var slot))
            _spillSlots[(depth, type)] = slot = EntryAlloca(type, $"stack{depth}");
        return slot;
    }

    /// <summary>Translates one instruction; returns whether it ended the block.</summary>
    private bool TranslateInstruction(ILInstruction instruction, int next)
    {
        var op = instruction.OpCode;
        object? operand = instruction.Operand;
        EnterInstruction(instruction.Offset);
        switch (op.Name)
        {
            case "nop":
                break;
            case "volatile.":
                _volatile = true;
                break;
            case "unaligned.":
                _unaligned = true;
                break;
            case "constrained.":
                _constrained = ResolveType(operand);
                break;
            case "tail." or "readonly.":
                break;
            case "break":
                _builder.Call(_generator.GetIntrinsic("llvm.debugtrap", new FunctionType(LLVMType.Void, [])), []);
                break;

            // Arguments and locals
            case "ldarg.0" or "ldarg.1" or "ldarg.2" or "ldarg.3":
                LoadArgument(op.Name[^1] - '0');
                break;
            case "ldarg.s" or "ldarg":
                LoadArgument((int)operand!);
                break;
            case "ldarga.s" or "ldarga":
                Push(_argumentSlots[(int)operand!], StackKind.Ref);
                break;
            case "starg.s" or "starg":
                StoreValue(Pop(), _argumentSlots[(int)operand!], _argumentTypes[(int)operand!]);
                break;
            case "ldloc.0" or "ldloc.1" or "ldloc.2" or "ldloc.3":
                LoadLocal(op.Name[^1] - '0');
                break;
            case "ldloc.s" or "ldloc":
                LoadLocal((int)operand!);
                break;
            case "ldloca.s" or "ldloca":
                Push(_localSlots[(int)operand!], StackKind.Ref);
                break;
            case "stloc.0" or "stloc.1" or "stloc.2" or "stloc.3":
                StoreValue(Pop(), _localSlots[op.Name[^1] - '0'], _localTypes[op.Name[^1] - '0']);
                break;
            case "stloc.s" or "stloc":
                StoreValue(Pop(), _localSlots[(int)operand!], _localTypes[(int)operand!]);
                break;

            // Constants
            case "ldnull":
                Push(new ConstantNull(LLVMType.Ptr), StackKind.Ref);
                break;
            case "ldc.i4.m1":
                Push(ConstantInt.Get(LLVMType.I32, -1), StackKind.Int32);
                break;
            case "ldc.i4.0" or "ldc.i4.1" or "ldc.i4.2" or "ldc.i4.3" or "ldc.i4.4" or "ldc.i4.5" or "ldc.i4.6" or "ldc.i4.7" or "ldc.i4.8":
                Push(ConstantInt.Get(LLVMType.I32, op.Name[^1] - '0'), StackKind.Int32);
                break;
            case "ldc.i4.s" or "ldc.i4":
                Push(ConstantInt.Get(LLVMType.I32, Convert.ToInt64(operand)), StackKind.Int32);
                break;
            case "ldc.i8":
                Push(ConstantInt.Get(LLVMType.I64, (long)operand!), StackKind.Int64);
                break;
            case "ldc.r4":
                Push(new ConstantFloat(LLVMType.Float, (float)operand!), StackKind.Float);
                break;
            case "ldc.r8":
                Push(new ConstantFloat(LLVMType.Double, (double)operand!), StackKind.Float);
                break;

            // The stack
            case "dup":
                var top = Pop();
                _stack.Add(top);
                _stack.Add(top);
                break;
            case "pop":
                Pop();
                break;

            // Arithmetic
            case "add": Arithmetic(BinaryOp.Add, BinaryOp.FAdd); break;
            case "sub": Arithmetic(BinaryOp.Sub, BinaryOp.FSub); break;
            case "mul": Arithmetic(BinaryOp.Mul, BinaryOp.FMul); break;
            case "div": Division(BinaryOp.SDiv, BinaryOp.FDiv); break;
            case "div.un": Division(BinaryOp.UDiv, null); break;
            case "rem": Division(BinaryOp.SRem, BinaryOp.FRem); break;
            case "rem.un": Division(BinaryOp.URem, null); break;
            case "and": Arithmetic(BinaryOp.And, null); break;
            case "or": Arithmetic(BinaryOp.Or, null); break;
            case "xor": Arithmetic(BinaryOp.Xor, null); break;
            case "shl": Shift(BinaryOp.Shl); break;
            case "shr": Shift(BinaryOp.AShr); break;
            case "shr.un": Shift(BinaryOp.LShr); break;
            case "neg":
            {
                var value = Pop();
                if (value.Kind == StackKind.Float)
                    Push(_builder.Binary(BinaryOp.FSub, new ConstantFloat((FloatingPointType)value.Value.Type, -0.0), value.Value), StackKind.Float);
                else
                    Push(_builder.Binary(BinaryOp.Sub, ConstantInt.Get(IntegerOf(value), 0), IntegerValue(value)), IntegerKind(value));
                break;
            }
            case "not":
            {
                var value = Pop();
                Push(_builder.Binary(BinaryOp.Xor, IntegerValue(value), ConstantInt.Get(IntegerOf(value), -1)), IntegerKind(value));
                break;
            }

            // Conversions
            case "conv.i1": ConvertToInteger(8, signed: true, StackKind.Int32); break;
            case "conv.u1": ConvertToInteger(8, signed: false, StackKind.Int32); break;
            case "conv.i2": ConvertToInteger(16, signed: true, StackKind.Int32); break;
            case "conv.u2": ConvertToInteger(16, signed: false, StackKind.Int32); break;
            case "conv.i4": ConvertToInteger(32, signed: true, StackKind.Int32); break;
            case "conv.u4": ConvertToInteger(32, signed: false, StackKind.Int32); break;
            case "conv.i8": ConvertToInteger(64, signed: true, StackKind.Int64); break;
            case "conv.u8": ConvertToInteger(64, signed: false, StackKind.Int64); break;
            case "conv.i": ConvertToInteger(_types.NativeInt.Bits, signed: true, StackKind.NativeInt); break;
            case "conv.u": ConvertToInteger(_types.NativeInt.Bits, signed: false, StackKind.NativeInt); break;
            case "conv.r4": ConvertToFloat(LLVMType.Float, unsigned: false); break;
            case "conv.r8": ConvertToFloat(LLVMType.Double, unsigned: false); break;
            case "conv.r.un": ConvertToFloat(LLVMType.Double, unsigned: true); break;

            // Comparisons
            case "ceq": CompareToInt("eq", unordered: false); break;
            case "cgt": CompareToInt("gt", unordered: false); break;
            case "cgt.un": CompareToInt("gt", unordered: true); break;
            case "clt": CompareToInt("lt", unordered: false); break;
            case "clt.un": CompareToInt("lt", unordered: true); break;

            // Control flow
            case "br" or "br.s":
                _builder.Br(Successor((int)operand!));
                return true;
            case "brtrue" or "brtrue.s" or "brfalse" or "brfalse.s":
            {
                var value = Pop();
                bool onTrue = op.Name.StartsWith("brtrue", StringComparison.Ordinal);
                // A constant condition (Arch.IsX86_64): only the side taken is compiled.
                if (value.Value is ConstantInt constant)
                {
                    _builder.Br(Successor(constant.Value.IsZero != onTrue ? (int)operand! : next));
                    return true;
                }
                Value isTrue = value.Kind == StackKind.Ref
                    ? _builder.ICmp(IntPredicate.Ne, value.Value, new ConstantNull(LLVMType.Ptr))
                    : _builder.ICmp(IntPredicate.Ne, IntegerValue(value), ConstantInt.Get(IntegerOf(value), 0));
                var target = Successor((int)operand!);
                var fallThrough = Successor(next);
                if (onTrue)
                    _builder.CondBr(isTrue, target, fallThrough);
                else
                    _builder.CondBr(isTrue, fallThrough, target);
                return true;
            }
            case "beq" or "beq.s": return CompareAndBranch("eq", false, (int)operand!, next);
            case "bne.un" or "bne.un.s": return CompareAndBranch("ne", true, (int)operand!, next);
            case "bge" or "bge.s": return CompareAndBranch("ge", false, (int)operand!, next);
            case "bge.un" or "bge.un.s": return CompareAndBranch("ge", true, (int)operand!, next);
            case "bgt" or "bgt.s": return CompareAndBranch("gt", false, (int)operand!, next);
            case "bgt.un" or "bgt.un.s": return CompareAndBranch("gt", true, (int)operand!, next);
            case "ble" or "ble.s": return CompareAndBranch("le", false, (int)operand!, next);
            case "ble.un" or "ble.un.s": return CompareAndBranch("le", true, (int)operand!, next);
            case "blt" or "blt.s": return CompareAndBranch("lt", false, (int)operand!, next);
            case "blt.un" or "blt.un.s": return CompareAndBranch("lt", true, (int)operand!, next);
            case "switch":
            {
                var value = Coerce(Pop(), LLVMType.I32);
                var targets = (int[])operand!;
                var instruction32 = _builder.Switch(value, Successor(next));
                for (int i = 0; i < targets.Length; i++)
                    instruction32.AddCase(ConstantInt.Get(LLVMType.I32, i), Successor(targets[i]));
                return true;
            }
            case "ret":
            {
                if (_returnBuffer != null)
                {
                    StoreValue(Pop(), _returnBuffer, _method.Signature.ReturnType);
                    _builder.RetVoid();
                    return true;
                }
                var returnType = _types.Storage(_method.Signature.ReturnType);
                if (returnType is VoidType)
                    _builder.RetVoid();
                else
                    _builder.Ret(Coerce(Pop(), returnType));
                return true;
            }

            // Calls
            case "call" or "callvirt":
            {
                var target = ResolveMethod(operand);
                if (_constrained is { } constrained)
                {
                    _constrained = null;
                    ConstrainedCall(constrained, target, op.Name);
                    break;
                }
                if (target.IsImplementedByCompiler)
                {
                    CallIntrinsic(target);
                    break;
                }
                // callvirt checks `this` for null even when it calls directly: C# relies on that.
                if (op.Name == "callvirt" && !target.IsStatic && !target.OwningType.IsValueType)
                    NullCheck(This(target));
                Call(target, null, dispatch: op.Name == "callvirt" && IsOverridable(target));
                break;
            }
            case "calli":
                CallIndirect(_method.Module.ResolveStandaloneMethodSignature(MetadataTokens.EntityHandle((int)operand!), _method.GenericContext));
                break;
            case "ldstr":
            {
                var handle = (System.Reflection.Metadata.UserStringHandle)MetadataTokens.Handle((int)operand!);
                Push(_generator.GetStringLiteral(_method.Module.Metadata.GetUserString(handle)), StackKind.Ref);
                break;
            }

            // Types of objects
            case "isinst" or "castclass":
            {
                var type = CastTarget(ResolveType(operand), op.Name);
                var instance = Pop();
                var result = IsInstanceOf(instance.Value, type);
                if (op.Name == "castclass")
                {
                    // Not null, yet not of the type.
                    var isNotNull = _builder.ICmp(IntPredicate.Ne, instance.Value, new ConstantNull(LLVMType.Ptr));
                    var failed = _builder.ICmp(IntPredicate.Eq, result, new ConstantNull(LLVMType.Ptr));
                    ThrowIf(_builder.Binary(BinaryOp.And, isNotNull, failed), ThrowKind.InvalidCast);
                    Push(instance.Value, StackKind.Ref);
                }
                else
                {
                    Push(result, StackKind.Ref);
                }
                break;
            }
            case "box":
            {
                var type = ResolveType(operand);
                var value = Pop();
                if (type is not MetadataType { IsValueType: true } valueType)
                {
                    _stack.Add(value); // boxing a reference type does nothing
                    break;
                }
                if (Nullables.IsNullable(valueType))
                {
                    BoxNullable(value, valueType, IsNullTestOfBox(next));
                    break;
                }
                if (IsNullTestOfBox(next))
                {
                    // box T; brtrue: how generic code compares a T with null. A boxed value
                    // isn't null, so there's no need for the box: anything non-null will do.
                    Push(_generator.GetTypeInfo(valueType), StackKind.Ref);
                    break;
                }
                var boxed = NewObject(valueType);
                StoreValue(value, BoxedValue(boxed), valueType);
                Push(boxed, StackKind.Ref);
                break;
            }
            case "unbox.any" or "unbox":
            {
                var type = ResolveType(operand);
                var instance = Pop();
                if (Nullables.IsNullable(type))
                {
                    if (op.Name == "unbox")
                        throw new NotSupportedException($"unbox to a Nullable<T> (in {_method})");
                    UnboxNullable(instance, (MetadataType)type);
                    break;
                }
                if (type is not MetadataType { IsValueType: true } valueType)
                {
                    if (op.Name == "unbox")
                        throw new BadImageFormatException($"{_method} unboxes a reference type");
                    var reference = CastTarget(type, op.Name);
                    var result = IsInstanceOf(instance.Value, reference);
                    var isNotNull = _builder.ICmp(IntPredicate.Ne, instance.Value, new ConstantNull(LLVMType.Ptr));
                    ThrowIf(_builder.Binary(BinaryOp.And, isNotNull, _builder.ICmp(IntPredicate.Eq, result, new ConstantNull(LLVMType.Ptr))), ThrowKind.InvalidCast);
                    Push(instance.Value, StackKind.Ref);
                    break;
                }
                // The object must be a boxed value of exactly this type.
                NullCheck(instance);
                var checkedInstance = IsInstanceOf(instance.Value, valueType);
                ThrowIf(_builder.ICmp(IntPredicate.Eq, checkedInstance, new ConstantNull(LLVMType.Ptr)), ThrowKind.InvalidCast);
                var address = BoxedValue(checkedInstance);
                if (op.Name == "unbox")
                    Push(address, StackKind.Ref);
                else
                    _stack.Add(LoadValue(address, valueType));
                break;
            }
            case "ldftn":
                Push(_generator.GetFunction(ResolveMethod(operand)), StackKind.Ref);
                break;
            case "ldvirtftn":
            {
                var target = ResolveMethod(operand);
                var instance = Pop();
                NullCheck(instance);
                // A method nothing can override is the one to call; a value type's (C# does
                // ldvirtftn for one that implements an interface method) through the stub that
                // skips the box's header.
                Push(!IsOverridable(target) ? (target.OwningType.IsValueType ? _generator.GetUnboxingStub(target) : _generator.GetFunction(target))
                    : target.OwningType.IsInterface ? InterfaceMethod(instance.Value, target)
                    : VirtualMethod(instance.Value, target), StackKind.Ref);
                break;
            }

            // Memory through pointers
            case "ldind.i1": LoadIndirect(LLVMType.I8, Extension.Sign, StackKind.Int32); break;
            case "ldind.u1": LoadIndirect(LLVMType.I8, Extension.Zero, StackKind.Int32); break;
            case "ldind.i2": LoadIndirect(LLVMType.I16, Extension.Sign, StackKind.Int32); break;
            case "ldind.u2": LoadIndirect(LLVMType.I16, Extension.Zero, StackKind.Int32); break;
            case "ldind.i4" or "ldind.u4": LoadIndirect(LLVMType.I32, Extension.None, StackKind.Int32); break;
            case "ldind.i8": LoadIndirect(LLVMType.I64, Extension.None, StackKind.Int64); break;
            case "ldind.i": LoadIndirect(_types.NativeInt, Extension.None, StackKind.NativeInt); break;
            case "ldind.r4": LoadIndirect(LLVMType.Float, Extension.None, StackKind.Float); break;
            case "ldind.r8": LoadIndirect(LLVMType.Double, Extension.None, StackKind.Float); break;
            case "ldind.ref": LoadIndirect(LLVMType.Ptr, Extension.None, StackKind.Ref); break;
            case "stind.i1": StoreIndirect(LLVMType.I8); break;
            case "stind.i2": StoreIndirect(LLVMType.I16); break;
            case "stind.i4": StoreIndirect(LLVMType.I32); break;
            case "stind.i8": StoreIndirect(LLVMType.I64); break;
            case "stind.i": StoreIndirect(_types.NativeInt); break;
            case "stind.r4": StoreIndirect(LLVMType.Float); break;
            case "stind.r8": StoreIndirect(LLVMType.Double); break;
            case "stind.ref": StoreIndirect(LLVMType.Ptr); break;

            case "newobj":
            {
                var constructor = ResolveMethod(operand);
                if (constructor.IsRuntimeImplemented)
                    NewDelegate(constructor, instruction.Offset);
                else
                    NewObject(constructor);
                break;
            }

            // Fields
            case "ldfld":
            {
                var field = ResolveField(operand);
                _stack.Add(LoadValue(FieldAddress(Pop(), field), field.FieldType, FieldLayoutOf(field)));
                break;
            }
            case "ldflda":
            {
                var field = ResolveField(operand);
                Push(FieldAddress(Pop(), field), StackKind.Ref);
                break;
            }
            case "stfld":
            {
                var field = ResolveField(operand);
                var value = Pop();
                StoreValue(value, FieldAddress(Pop(), field), field.FieldType, FieldLayoutOf(field));
                break;
            }
            case "ldsfld":
            {
                var field = ResolveField(operand);
                if (field.IsProcessorStatic)
                    LoadProcessorStatic(field);
                else
                    _stack.Add(LoadValue(StaticFieldAddress(field), field.FieldType));
                break;
            }
            case "ldsflda":
            {
                var field = ResolveField(operand);
                if (field.IsProcessorStatic)
                    ProcessorStaticAddress(field);
                else
                    Push(StaticFieldAddress(field), StackKind.Ref);
                break;
            }
            case "stsfld":
            {
                var field = ResolveField(operand);
                if (field.IsProcessorStatic)
                    StoreProcessorStatic(field);
                else
                    StoreValue(Pop(), StaticFieldAddress(field), field.FieldType);
                break;
            }

            // Values through addresses
            case "ldobj":
            {
                var type = ResolveType(operand);
                _stack.Add(LoadValue(Address(Pop()), type));
                break;
            }
            case "stobj":
            {
                var type = ResolveType(operand);
                var value = Pop();
                StoreValue(value, Address(Pop()), type);
                break;
            }
            case "initobj":
            {
                var type = ResolveType(operand);
                var address = Address(Pop());
                ZeroMemory(_builder.Block!, address, type);
                break;
            }
            case "cpobj":
            {
                var type = ResolveType(operand);
                var source = Address(Pop());
                var destination = Address(Pop());
                StoreValue(LoadValue(source, type), destination, type);
                break;
            }
            // Arrays
            case "newarr":
            {
                var elementType = ResolveType(operand);
                var arrayType = _generator.Context.GetArrayType(elementType, 1, isSzArray: true);
                var length = Coerce(new StackValue(IntegerValue(Pop()), StackKind.NativeInt), _types.NativeInt);
                ThrowIf(_builder.ICmp(IntPredicate.Slt, length, ConstantInt.Get(_types.NativeInt, 0)), ThrowKind.Overflow);
                // Throws OutOfMemoryException rather than return null.
                var newArray = _generator.GetFunction(_generator.Runtime.NewArray($"newarr {elementType} in {_method}"));
                var array = EmitCall(newArray, [_generator.GetTypeInfo(arrayType), length]);
                _nonNull.Add(array);
                Push(array, StackKind.Ref);
                break;
            }
            case "ldlen":
                Push(_builder.Cast(CastOp.ZExt, ArrayLength(Pop()), _types.NativeInt), StackKind.NativeInt);
                break;
            case "ldelem.i1" or "ldelem.u1" or "ldelem.i2" or "ldelem.u2" or "ldelem.i4" or "ldelem.u4" or "ldelem.i8"
                or "ldelem.i" or "ldelem.r4" or "ldelem.r8" or "ldelem.ref":
                LoadElement(ElementType(op.Name[7..]));
                break;
            case "ldelem":
                LoadElement(ResolveType(operand));
                break;
            case "stelem.i1" or "stelem.i2" or "stelem.i4" or "stelem.i8" or "stelem.i" or "stelem.r4" or "stelem.r8" or "stelem.ref":
                StoreElement(ElementType(op.Name[7..]));
                break;
            case "stelem":
                StoreElement(ResolveType(operand));
                break;
            case "ldelema":
            {
                // TODO: .NET checks the array's exact type here for arrays of references (unless readonly.).
                var elementType = ResolveType(operand);
                var index = Pop();
                Push(ElementAddress(Pop(), index, elementType), StackKind.Ref);
                break;
            }

            case "ldtoken":
            {
                // Only fields, for RuntimeHelpers.InitializeArray: their global stands for the handle.
                var handle = MetadataTokens.EntityHandle((int)operand!);
                bool isField = handle.Kind == System.Reflection.Metadata.HandleKind.FieldDefinition
                    || (handle.Kind == System.Reflection.Metadata.HandleKind.MemberReference
                        && _method.Module.Metadata.GetMemberReference((System.Reflection.Metadata.MemberReferenceHandle)handle).GetKind()
                            == System.Reflection.Metadata.MemberReferenceKind.Field);
                if (!isField)
                    throw new NotSupportedException($"ldtoken of a type or method (in {_method})");
                var field = ResolveField(operand);
                _stack.Add(new StackValue(_generator.GetStaticField(field), StackKind.ValueType, field.FieldType));
                _tokenFields[_stack[^1].Value] = field;
                break;
            }
            case "localloc":
            {
                // stackalloc: memory in this frame until the method returns.
                var size = Coerce(new StackValue(IntegerValue(Pop()), StackKind.NativeInt), _types.NativeInt);
                var memory = _builder.Alloca(LLVMType.I8, 16, count: size);
                if (_localsInit)
                    _builder.Call(_generator.Memset, [memory, ConstantInt.Get(LLVMType.I8, 0), size, ConstantInt.Bool(false)]);
                Push(memory, StackKind.Ref);
                break;
            }
            case "sizeof":
                Push(ConstantInt.Get(LLVMType.I32, _types.SizeOf(ResolveType(operand))), StackKind.Int32);
                break;
            // Exceptions
            case "throw" or "rethrow" or "leave" or "leave.s" or "endfinally" or "endfilter":
                return TranslateExceptionInstruction(op.Name, instruction.Offset, operand);
            default:
                throw new NotSupportedException($"the {op.Name} instruction (in {_method})");
        }
        return false;
    }

    /// <summary>Whether the instruction at offset next (right after a box) tests the box for null: brtrue or brfalse, in the same block.</summary>
    private bool IsNullTestOfBox(int next)
    {
        if (next < 0 || _blockStarts.Contains(next))
            return false;
        var op = _il[_indexByOffset[next]].OpCode;
        return op == OpCodes.Brtrue || op == OpCodes.Brtrue_S || op == OpCodes.Brfalse || op == OpCodes.Brfalse_S;
    }

    private void Push(Value value, StackKind kind) => _stack.Add(new StackValue(value, kind));

    private StackValue Pop()
    {
        if (_stack.Count == 0)
            throw new BadImageFormatException($"{_method} pops from an empty stack");
        var value = _stack[^1];
        _stack.RemoveAt(_stack.Count - 1);
        return value;
    }

    // Tokens in a generic method's IL (or a generic type's) mean what they do in this instantiation: !0 is List<int>'s int.
    private MethodDesc ResolveMethod(object? token) => _method.Module.ResolveMethod(MetadataTokens.EntityHandle((int)token!), _method.GenericContext);
    private FieldDesc ResolveField(object? token) => _method.Module.ResolveField(MetadataTokens.EntityHandle((int)token!), _method.GenericContext);
    private TypeDesc ResolveType(object? token) => _method.Module.ResolveType(MetadataTokens.EntityHandle((int)token!), _method.GenericContext);

    private void LoadArgument(int index)
    {
        var value = LoadValue(_argumentSlots[index], _argumentTypes[index]);
        if (index == 0 && _thisIsNonNull)
            _nonNull.Add(value.Value);
        _stack.Add(value);
    }

    private void LoadLocal(int index) => _stack.Add(LoadValue(_localSlots[index], _localTypes[index]));

    /// <summary>
    /// Loads a value of the type from memory onto the stack; a struct is copied into a new
    /// temporary. Takes any volatile. and unaligned. prefix.
    /// </summary>
    private StackValue LoadValue(Value address, TypeDesc type, FieldLayout? field = null)
    {
        if (_types.IsStruct(type))
        {
            TakeAlignment();
            var temporary = Temporary(type);
            Copy(temporary, address, type, TakeVolatile());
            return new StackValue(temporary, StackKind.ValueType, type);
        }
        return ToStack(_builder.Load(_types.Storage(type), address, AccessAlignment(type, field), TakeVolatile()), type);
    }

    /// <summary>Stores a stack value as the type to memory. Takes any volatile. and unaligned. prefix.</summary>
    private void StoreValue(StackValue value, Value address, TypeDesc type, FieldLayout? field = null)
    {
        if (_types.IsStruct(type))
        {
            if (value.Kind != StackKind.ValueType)
                throw new BadImageFormatException($"{_method} stores a {value.Kind} as a {type}");
            TakeAlignment();
            Copy(address, value.Value, type, TakeVolatile());
            return;
        }
        _builder.Store(Coerce(value, _types.Storage(type)), address, AccessAlignment(type, field), TakeVolatile());
    }

    /// <summary>
    /// The alignment to give a load or store: 1 after unaligned., a packed or explicitly placed
    /// field's own, and otherwise the type's natural one (no explicit alignment).
    /// </summary>
    private int? AccessAlignment(TypeDesc type, FieldLayout? field)
    {
        if (TakeAlignment() is { } unaligned)
            return unaligned;
        return field != null && field.Alignment < _types.AlignmentOf(type) ? field.Alignment : null;
    }

    private void Copy(Value destination, Value source, TypeDesc type, bool isVolatile) =>
        _builder.Call(_generator.Memcpy, [destination, source, ConstantInt.Get(_types.NativeInt, _types.SizeOf(type)), ConstantInt.Bool(isVolatile)]);

    private void ZeroMemory(BasicBlock block, Value address, TypeDesc type)
    {
        if (_types.IsStruct(type))
        {
            var memset = _generator.Memset;
            block.Append(new CallInstruction(memset.FunctionType, memset,
                [address, ConstantInt.Get(LLVMType.I8, 0), ConstantInt.Get(_types.NativeInt, _types.SizeOf(type)), ConstantInt.Bool(false)]));
        }
        else
        {
            block.Append(new StoreInstruction(new ConstantZero(_types.Storage(type)), address));
        }
    }

    private FieldLayout FieldLayoutOf(FieldDesc field) => _types.GetLayout(field.OwningType).Fields[field];

    /// <summary>An instance field's address in the object, struct or struct value the stack value points to.</summary>
    private Value FieldAddress(StackValue instance, FieldDesc field)
    {
        if (field.IsStatic)
            throw new NotSupportedException($"ldfld and stfld of static field {field} (in {_method})");
        if (!field.OwningType.IsValueType)
            NullCheck(instance);
        Value address = instance.Kind == StackKind.ValueType ? instance.Value : Address(instance);
        int offset = FieldLayoutOf(field).Offset;
        return offset == 0 ? address : _builder.GetElementPtr(LLVMType.I8, address, [ConstantInt.Get(_types.NativeInt, offset)]);
    }

    /// <summary>A static field's global, after running its type's static constructor if that's due.</summary>
    private Value StaticFieldAddress(FieldDesc field)
    {
        if (!field.IsStatic)
            throw new BadImageFormatException($"{_method} uses instance field {field} as a static one");
        var type = field.OwningType;
        bool inOwnStaticConstructor = _method.IsStaticConstructor && _method.OwningType == type;
        if (!inOwnStaticConstructor && _generator.GetStaticConstructorCheck(type) is { } check)
            EmitCall(check, []);
        return _generator.GetStaticField(field);
    }

    /// <summary>A value of the type, as it is on the stack: narrower integers widened to 32 bits.</summary>
    private StackValue ToStack(Value value, TypeDesc type)
    {
        if (value.Type is IntegerType { Bits: < 32 })
            value = _builder.Cast(_types.Extension(type) == Extension.Sign ? CastOp.SExt : CastOp.ZExt, value, LLVMType.I32);
        return new StackValue(value, _types.Kind(type));
    }

    /// <summary>
    /// A stack value as the given LLVM type: integers truncated or sign-extended (as IL does
    /// when storing an int32 into a native int location), between pointers and integers, and
    /// between float and double.
    /// </summary>
    private Value Coerce(StackValue stackValue, LLVMType target)
    {
        var value = stackValue.Value;
        switch (value.Type, target)
        {
            case var (from, to) when from.Equals(to):
                return value;
            case (IntegerType from, IntegerType to):
                return _builder.Cast(from.Bits > to.Bits ? CastOp.Trunc : CastOp.SExt, value, to);
            case (IntegerType, PointerType):
                return _builder.Cast(CastOp.IntToPtr, Coerce(stackValue, _types.NativeInt), target);
            case (PointerType, IntegerType):
                return Coerce(new StackValue(_builder.Cast(CastOp.PtrToInt, value, _types.NativeInt), StackKind.NativeInt), target);
            case (FloatingPointType from, FloatingPointType to):
                return _builder.Cast(from.Bits < to.Bits ? CastOp.FPExt : CastOp.FPTrunc, value, to);
            default:
                throw new NotSupportedException($"using a {stackValue.Kind} ({value.Type}) as a {target} (in {_method})");
        }
    }

    /// <summary>An integer stack value; a Ref is converted to a native int.</summary>
    private Value IntegerValue(StackValue value) => value.Kind switch
    {
        StackKind.Int32 or StackKind.Int64 or StackKind.NativeInt => value.Value,
        StackKind.Ref => Coerce(value, _types.NativeInt),
        _ => throw new NotSupportedException($"integer operations on a {value.Kind} (in {_method})"),
    };

    private IntegerType IntegerOf(StackValue value) => (IntegerType)IntegerValue(value).Type;

    private static StackKind IntegerKind(StackValue value) => value.Kind == StackKind.Ref ? StackKind.NativeInt : value.Kind;

    /// <summary>Two integer operands brought to a common type: native int if either is one (or a Ref), else the wider.</summary>
    private (Value Left, Value Right, StackKind Kind) Unify(StackValue left, StackValue right)
    {
        var kinds = new[] { IntegerKind(left), IntegerKind(right) };
        var kind = kinds.Contains(StackKind.NativeInt) ? StackKind.NativeInt : kinds.Contains(StackKind.Int64) ? StackKind.Int64 : StackKind.Int32;
        var type = _types.StackType(kind);
        return (Coerce(new StackValue(IntegerValue(left), kind), type), Coerce(new StackValue(IntegerValue(right), kind), type), kind);
    }

    /// <summary>Two float operands brought to a common type: double if either is one.</summary>
    private (Value Left, Value Right) UnifyFloats(StackValue left, StackValue right)
    {
        if (left.Kind != StackKind.Float || right.Kind != StackKind.Float)
            throw new BadImageFormatException($"{_method} mixes a float with a {(left.Kind == StackKind.Float ? right.Kind : left.Kind)}");
        LLVMType type = left.Value.Type.Equals(LLVMType.Double) || right.Value.Type.Equals(LLVMType.Double) ? LLVMType.Double : LLVMType.Float;
        return (Coerce(left, type), Coerce(right, type));
    }

    private void Arithmetic(BinaryOp integerOp, BinaryOp? floatOp)
    {
        var right = Pop();
        var left = Pop();
        if (left.Kind == StackKind.Float || right.Kind == StackKind.Float)
        {
            var (l, r) = UnifyFloats(left, right);
            Push(_builder.Binary(floatOp ?? throw new BadImageFormatException($"{integerOp} of floats in {_method}"), l, r), StackKind.Float);
            return;
        }

        // Pointer arithmetic: a pointer plus or minus an integer is a pointer, the difference of two pointers an integer.
        if (integerOp is BinaryOp.Add or BinaryOp.Sub && (left.Kind == StackKind.Ref || right.Kind == StackKind.Ref)
            && !(left.Kind == StackKind.Ref && right.Kind == StackKind.Ref && integerOp == BinaryOp.Add))
        {
            if (left.Kind == StackKind.Ref && right.Kind == StackKind.Ref)
            {
                var (l, r, kind) = Unify(left, right);
                Push(_builder.Binary(BinaryOp.Sub, l, r), kind);
                return;
            }
            bool pointerOnLeft = left.Kind == StackKind.Ref;
            var (pointer, offset) = pointerOnLeft ? (left, right) : (right, left);
            if (integerOp == BinaryOp.Sub && !pointerOnLeft)
                throw new BadImageFormatException($"{_method} subtracts a pointer from an integer");
            Value bytes = Coerce(new StackValue(IntegerValue(offset), IntegerKind(offset)), _types.NativeInt);
            if (integerOp == BinaryOp.Sub)
                bytes = _builder.Binary(BinaryOp.Sub, ConstantInt.Get(_types.NativeInt, 0), bytes);
            Push(_builder.GetElementPtr(LLVMType.I8, pointer.Value, [bytes]), StackKind.Ref);
            return;
        }

        var (a, b, resultKind) = Unify(left, right);
        Push(_builder.Binary(integerOp, a, b), resultKind);
    }

    /// <summary>div, rem and their unsigned forms, throwing where .NET does.</summary>
    private void Division(BinaryOp integerOp, BinaryOp? floatOp)
    {
        var right = Pop();
        var left = Pop();
        if (left.Kind == StackKind.Float || right.Kind == StackKind.Float)
        {
            var (l, r) = UnifyFloats(left, right);
            Push(_builder.Binary(floatOp ?? throw new BadImageFormatException($"{integerOp} of floats in {_method}"), l, r), StackKind.Float);
            return;
        }

        var (a, b, kind) = Unify(left, right);
        var type = (IntegerType)a.Type;
        if (b is not ConstantInt { Value.IsZero: false })
            ThrowIf(_builder.ICmp(IntPredicate.Eq, b, ConstantInt.Get(type, 0)), ThrowKind.DivideByZero);
        // MinValue / -1 doesn't fit (and rem would overflow computing it).
        bool signed = integerOp is BinaryOp.SDiv or BinaryOp.SRem;
        if (signed && !(b is ConstantInt divisor && divisor.Value != -1))
        {
            var isMin = _builder.ICmp(IntPredicate.Eq, a, ConstantInt.Get(type, BigInteger.MinusOne << (type.Bits - 1)));
            var isMinusOne = _builder.ICmp(IntPredicate.Eq, b, ConstantInt.Get(type, -1));
            ThrowIf(_builder.Binary(BinaryOp.And, isMin, isMinusOne), ThrowKind.Overflow);
        }
        Push(_builder.Binary(integerOp, a, b), kind);
    }

    /// <summary>
    /// shl, shr and shr.un. The amount is masked to the operand's width, as .NET does; LLVM's
    /// result for wider shifts would be poison.
    /// </summary>
    private void Shift(BinaryOp op)
    {
        var amount = Pop();
        var value = Pop();
        var type = IntegerOf(value);
        var bits = _builder.Binary(BinaryOp.And,
            Coerce(new StackValue(IntegerValue(amount), IntegerKind(amount)), type), ConstantInt.Get(type, type.Bits - 1));
        Push(_builder.Binary(op, IntegerValue(value), bits), IntegerKind(value));
    }

    /// <summary>
    /// conv.i1 to conv.u: integers truncate or extend; floats convert saturating (NaN is 0), as
    /// .NET does since .NET 9. Results narrower than 32 bits are widened back for the stack.
    /// </summary>
    private void ConvertToInteger(int bits, bool signed, StackKind resultKind)
    {
        var value = Pop();
        var type = IntegerType.Get(bits);
        Value result;
        if (value.Kind == StackKind.Float)
        {
            var source = (FloatingPointType)value.Value.Type;
            string name = $"llvm.fpto{(signed ? "si" : "ui")}.sat.i{bits}.f{source.Bits}";
            result = _builder.Call(_generator.GetIntrinsic(name, new FunctionType(type, [source])), [value.Value]);
        }
        else
        {
            var integer = IntegerValue(value);
            int from = ((IntegerType)integer.Type).Bits;
            result = from == bits ? integer
                : from > bits ? _builder.Cast(CastOp.Trunc, integer, type)
                : _builder.Cast(signed ? CastOp.SExt : CastOp.ZExt, integer, type);
        }
        if (bits < 32)
            result = _builder.Cast(signed ? CastOp.SExt : CastOp.ZExt, result, LLVMType.I32);
        Push(result, resultKind);
    }

    private void ConvertToFloat(FloatingPointType type, bool unsigned)
    {
        var value = Pop();
        if (value.Kind == StackKind.Float)
            Push(unsigned ? value.Value : Coerce(value, type), StackKind.Float);
        else
            Push(_builder.Cast(unsigned ? CastOp.UIToFP : CastOp.SIToFP, IntegerValue(value), type), StackKind.Float);
    }

    /// <summary>
    /// Compares the top two values. For integers, `unordered` means unsigned; for floats, that
    /// the comparison is true when either is NaN (ECMA-335's .un forms).
    /// </summary>
    private Value Compare(string comparison, bool unordered)
    {
        var right = Pop();
        var left = Pop();
        if (left.Kind == StackKind.Float || right.Kind == StackKind.Float)
        {
            var (l, r) = UnifyFloats(left, right);
            var predicate = (comparison, unordered) switch
            {
                ("eq", _) => FloatPredicate.Oeq,
                ("ne", _) => FloatPredicate.Une,
                ("gt", false) => FloatPredicate.Ogt,
                ("gt", true) => FloatPredicate.Ugt,
                ("ge", false) => FloatPredicate.Oge,
                ("ge", true) => FloatPredicate.Uge,
                ("lt", false) => FloatPredicate.Olt,
                ("lt", true) => FloatPredicate.Ult,
                ("le", false) => FloatPredicate.Ole,
                _ => FloatPredicate.Ule,
            };
            return _builder.FCmp(predicate, l, r);
        }

        var intPredicate = (comparison, unordered) switch
        {
            ("eq", _) => IntPredicate.Eq,
            ("ne", _) => IntPredicate.Ne,
            ("gt", false) => IntPredicate.Sgt,
            ("gt", true) => IntPredicate.Ugt,
            ("ge", false) => IntPredicate.Sge,
            ("ge", true) => IntPredicate.Uge,
            ("lt", false) => IntPredicate.Slt,
            ("lt", true) => IntPredicate.Ult,
            ("le", false) => IntPredicate.Sle,
            _ => IntPredicate.Ule,
        };
        if (left.Kind == StackKind.Ref && right.Kind == StackKind.Ref)
            return _builder.ICmp(intPredicate, left.Value, right.Value);
        var (a, b, _) = Unify(left, right);
        return _builder.ICmp(intPredicate, a, b);
    }

    private void CompareToInt(string comparison, bool unordered) =>
        Push(_builder.Cast(CastOp.ZExt, Compare(comparison, unordered), LLVMType.I32), StackKind.Int32);

    private bool CompareAndBranch(string comparison, bool unordered, int target, int next)
    {
        var condition = Compare(comparison, unordered);
        _builder.CondBr(condition, Successor(target), Successor(next));
        return true;
    }

    /// <summary>
    /// Calls the method with arguments from the stack; `self`, if given, is `this` instead of
    /// one from the stack (newobj's new object or struct). With dispatch, it calls whichever
    /// override `this` object's type has, through its vtable.
    /// </summary>
    private void Call(MethodDesc target, Value? self, bool dispatch)
    {
        var arguments = PopArguments(target.ArgumentTypes, self);
        Value callee = !dispatch ? _generator.GetFunction(target)
            : target.OwningType.IsInterface ? InterfaceMethod(arguments[0], target)
            : VirtualMethod(arguments[0], target);
        CallAndPush(_generator.SignatureOf(target), callee, arguments, target.ArgumentTypes, target.Signature.ReturnType);
    }

    /// <summary>The stack value `this` will be for a call to the instance method, with its arguments on the stack above it.</summary>
    private StackValue This(MethodDesc target)
    {
        int self = _stack.Count - 1 - target.Signature.ParameterTypes.Length;
        if (self < 0)
            throw new BadImageFormatException($"{_method} calls {target} with too few values on the stack");
        return _stack[self];
    }

    /// <summary>Pops arguments of the types, the last one first; self, if given, is the first instead of a value from the stack.</summary>
    private Value[] PopArguments(IReadOnlyList<TypeDesc> argumentTypes, Value? self)
    {
        var arguments = new Value[argumentTypes.Count];
        int first = self != null ? 1 : 0;
        for (int i = arguments.Length - 1; i >= first; i--)
            arguments[i] = Argument(Pop(), argumentTypes[i]);
        if (self != null)
            arguments[0] = self;
        return arguments;
    }

    /// <summary>
    /// Calls the callee (a method with the argument and return types: a function, or a pointer to
    /// one) and pushes what it returns: a struct through a temporary it writes to (the hidden first
    /// argument). The call says what the callee's parameters are (sret, extensions) itself, as a
    /// call through a pointer must.
    /// </summary>
    private void CallAndPush(FunctionType type, Value callee, Value[] arguments, IReadOnlyList<TypeDesc> argumentTypes, TypeDesc returnType)
    {
        if (_types.IsStruct(returnType))
        {
            var result = Temporary(returnType);
            var structCall = (CallBase)EmitCall(type, callee, [result, .. arguments]);
            _generator.AddCallSiteAttributes(structCall, argumentTypes, returnType);
            _stack.Add(new StackValue(result, StackKind.ValueType, returnType));
            return;
        }
        var call = (CallBase)EmitCall(type, callee, [.. arguments]);
        _generator.AddCallSiteAttributes(call, argumentTypes, returnType);
        if (call.Type is not VoidType)
            _stack.Add(ToStack(call, returnType));
    }

    /// <summary>calli: calls the function pointer on the stack, with the arguments below it.</summary>
    private void CallIndirect(System.Reflection.Metadata.MethodSignature<TypeDesc> signature)
    {
        if (signature.Header.IsInstance)
            throw new NotSupportedException($"calli with `this` (in {_method})");
        bool unmanaged = signature.Header.CallingConvention is not (System.Reflection.Metadata.SignatureCallingConvention.Default
            or System.Reflection.Metadata.SignatureCallingConvention.VarArgs);
        if (unmanaged && (_types.IsStruct(signature.ReturnType) || signature.ParameterTypes.Any(_types.IsStruct)))
            throw new NotSupportedException($"structs as parameters or the return value of unmanaged function pointers (in {_method})");
        var function = Address(Pop());
        var arguments = PopArguments(signature.ParameterTypes, null);
        CallAndPush(_generator.SignatureOf(signature.ParameterTypes, signature.ReturnType), function, arguments, signature.ParameterTypes, signature.ReturnType);
    }

    /// <summary>Whether a call to the method could end up in an override instead.</summary>
    private static bool IsOverridable(MethodDesc method) => method.IsVirtual && !method.IsFinal && !method.OwningType.IsSealed;

    /// <summary>
    /// constrained. T callvirt, which generic code uses to call methods on a T: `this` is a ref
    /// to a T. A T that's a reference type is loaded from it for an ordinary callvirt; a value
    /// type's own implementation is called with the ref as `this`, and one it inherits on the
    /// value boxed.
    /// </summary>
    private void ConstrainedCall(TypeDesc type, MethodDesc target, string instruction)
    {
        if (instruction == "call")
            throw new NotSupportedException($"static virtual interface methods ({target}, in {_method})");
        This(target);
        int self = _stack.Count - 1 - target.Signature.ParameterTypes.Length;
        var pointer = Address(_stack[self]);
        if (type is MetadataType { IsValueType: true } valueType)
        {
            if (VirtualMethods.FindValueTypeImplementation(valueType, target) is { } implementation)
            {
                Call(implementation, null, dispatch: false);
                return;
            }
            var boxed = NewObject(valueType);
            StoreValue(LoadValue(pointer, valueType), BoxedValue(boxed), valueType);
            _stack[self] = new StackValue(boxed, StackKind.Ref);
        }
        else
        {
            _stack[self] = new StackValue(_builder.Load(LLVMType.Ptr, pointer), StackKind.Ref);
            NullCheck(_stack[self]);
        }
        Call(target, null, dispatch: IsOverridable(target));
    }

    /// <summary>The method's override for the object's type: its slot in the vtable the object's TypeInfo has.</summary>
    private Value VirtualMethod(Value self, MethodDesc method)
    {
        var slot = VirtualMethods.SlotDefinition(method);
        int index = VirtualMethods.Slots(slot.OwningType).ToList().IndexOf(slot);
        var typeInfo = _builder.Load(LLVMType.Ptr, self);
        var entry = _builder.GetElementPtr(LLVMType.I8, typeInfo,
            [ConstantInt.Get(_types.NativeInt, CodeGenerator.TypeInfoVTableOffset + index * _types.PointerSize)]);
        return _builder.Load(LLVMType.Ptr, entry);
    }

    /// <summary>The object's method for an interface method, from its type's interface map.</summary>
    private Value InterfaceMethod(Value self, MethodDesc method)
    {
        var interfaceType = method.OwningType;
        int slot = VirtualMethods.InterfaceSlots(interfaceType).ToList().IndexOf(method);
        var find = _generator.GetFunction(_generator.Runtime.FindInterfaceMethod($"calling {method} in {_method}"));
        var function = _builder.Call(find, [self, _generator.GetTypeInfo(interfaceType), ConstantInt.Get(LLVMType.I32, slot)]);
        // The object's type doesn't implement the interface: can't happen in verifiable code.
        TrapIf(_builder.ICmp(IntPredicate.Eq, function, new ConstantNull(LLVMType.Ptr)));
        return function;
    }

    /// <summary>
    /// newobj: constructs a new object, or a new struct value, with the constructor and the
    /// arguments on the stack, and pushes it.
    /// </summary>
    private void NewObject(MethodDesc constructor)
    {
        var type = constructor.OwningType;
        if (StringConstructors.Replacement(constructor) is { } replacement)
        {
            // A string is allocated at its length, which only the constructor knows: it's a static method returning the string.
            Call(replacement, null, dispatch: false);
            return;
        }
        if (_types.IsStruct(type))
        {
            // A struct: construct it in a temporary, which becomes the value.
            var temporary = ZeroedTemporary(type);
            Call(constructor, temporary, dispatch: false);
            _stack.Add(new StackValue(temporary, StackKind.ValueType, type));
        }
        else if (!type.IsValueType)
        {
            var instance = NewObject(type);
            Call(constructor, instance, dispatch: false);
            Push(instance, StackKind.Ref);
        }
        else
        {
            throw new NotSupportedException($"newobj of primitive type {type} (in {_method})");
        }
    }

    /// <summary>A struct temporary, zeroed.</summary>
    private AllocaInstruction ZeroedTemporary(TypeDesc structType)
    {
        var temporary = Temporary(structType);
        ZeroMemory(_builder.Block!, temporary, structType);
        return temporary;
    }

    /// <summary>A new object of the type (its header set, its fields zero). The runtime throws OutOfMemoryException if the heap is full.</summary>
    private Value NewObject(MetadataType type)
    {
        var newObject = _generator.GetFunction(_generator.Runtime.NewObject($"creating a {type} in {_method}"));
        var instance = EmitCall(newObject, [_generator.GetTypeInfo(type)]);
        _nonNull.Add(instance);
        return instance;
    }

    /// <summary>The object if it's of the type (or derives from it), else null.</summary>
    private Value IsInstanceOf(Value instance, TypeDesc type)
    {
        var isInstanceOf = _generator.GetFunction(_generator.Runtime.IsInstanceOf($"checking for a {type} in {_method}"));
        return _builder.Call(isInstanceOf, [instance, _generator.GetTypeInfo(type)]);
    }

    /// <summary>Where a boxed value is in its box: right after the header.</summary>
    private Value BoxedValue(Value boxed) =>
        _builder.GetElementPtr(LLVMType.I8, boxed, [ConstantInt.Get(_types.NativeInt, _types.ObjectHeaderSize)]);

    /// <summary>The type isinst, castclass and unbox check against: a class, an interface, an array type, or a value type's boxed form.</summary>
    private TypeDesc CastTarget(TypeDesc type, string instruction) => type switch
    {
        // A boxed T? is a boxed T (or null).
        MetadataType nullable when Nullables.IsNullable(nullable) => nullable.Instantiation[0],
        MetadataType or Csosc.TypeSystem.ArrayType { IsSzArray: true } => type,
        _ => throw new NotSupportedException($"{instruction} to {type} (in {_method})"),
    };

    /// <summary>The element type an ldelem.X or stelem.X instruction names by its suffix.</summary>
    private TypeDesc ElementType(string suffix) => _generator.Context.GetPrimitiveType(suffix switch
    {
        "i1" => System.Reflection.Metadata.PrimitiveTypeCode.SByte,
        "u1" => System.Reflection.Metadata.PrimitiveTypeCode.Byte,
        "i2" => System.Reflection.Metadata.PrimitiveTypeCode.Int16,
        "u2" => System.Reflection.Metadata.PrimitiveTypeCode.UInt16,
        "i4" => System.Reflection.Metadata.PrimitiveTypeCode.Int32,
        "u4" => System.Reflection.Metadata.PrimitiveTypeCode.UInt32,
        "i8" => System.Reflection.Metadata.PrimitiveTypeCode.Int64,
        "i" => System.Reflection.Metadata.PrimitiveTypeCode.IntPtr,
        "r4" => System.Reflection.Metadata.PrimitiveTypeCode.Single,
        "r8" => System.Reflection.Metadata.PrimitiveTypeCode.Double,
        _ => System.Reflection.Metadata.PrimitiveTypeCode.Object,
    });

    /// <summary>The array's length, after checking it isn't null.</summary>
    private Value ArrayLength(StackValue array)
    {
        NullCheck(array);
        return _builder.Load(LLVMType.I32, _builder.GetElementPtr(LLVMType.I8, array.Value, [ConstantInt.Get(_types.NativeInt, _generator.ArrayLayout().LengthOffset)]));
    }

    /// <summary>An element's address, throwing if the array is null or the index out of range.</summary>
    private Value ElementAddress(StackValue array, StackValue index, TypeDesc elementType)
    {
        var i = Coerce(new StackValue(IntegerValue(index), IntegerKind(index)), _types.NativeInt);
        var length = _builder.Cast(CastOp.ZExt, ArrayLength(array), _types.NativeInt);
        // Unsigned, so a negative index is out of range too.
        ThrowIf(_builder.ICmp(IntPredicate.Uge, i, length), ThrowKind.IndexOutOfRange);
        var elements = _builder.GetElementPtr(LLVMType.I8, array.Value, [ConstantInt.Get(_types.NativeInt, _generator.ArrayLayout().ElementsOffset)]);
        var offset = _builder.Binary(BinaryOp.Mul, i, ConstantInt.Get(_types.NativeInt, _types.SizeOf(elementType)),
            ArithmeticFlags.NoUnsignedWrap | ArithmeticFlags.NoSignedWrap);
        return _builder.GetElementPtr(LLVMType.I8, elements, [offset]);
    }

    private void LoadElement(TypeDesc elementType)
    {
        var index = Pop();
        var array = Pop();
        _stack.Add(LoadValue(ElementAddress(array, index, elementType), elementType));
    }

    private void StoreElement(TypeDesc elementType)
    {
        var value = Pop();
        var index = Pop();
        var array = Pop();
        var address = ElementAddress(array, index, elementType);
        bool isObjectReference = elementType is MetadataType { IsValueType: false } or Csosc.TypeSystem.ArrayType;
        if (isObjectReference && value.Value is not ConstantNull)
        {
            // With covariance, an object[] can really be a string[].
            var canStore = _generator.GetFunction(_generator.Runtime.CanStore($"stelem in {_method}"));
            ThrowIf(_builder.ICmp(IntPredicate.Eq, _builder.Call(canStore, [array.Value, value.Value]), ConstantInt.Get(LLVMType.I8, 0)), ThrowKind.ArrayTypeMismatch);
        }
        StoreValue(value, address, elementType);
    }

    /// <summary>A stack value as an argument of the type: a struct as the pointer to its (temporary) copy.</summary>
    private Value Argument(StackValue value, TypeDesc type)
    {
        if (!_types.IsStruct(type))
            return Coerce(value, _types.Storage(type));
        if (value.Kind != StackKind.ValueType)
            throw new BadImageFormatException($"{_method} passes a {value.Kind} as a {type}");
        return value.Value;
    }

    private Value Address(StackValue address) => address.Kind switch
    {
        StackKind.Ref => address.Value,
        StackKind.NativeInt or StackKind.Int32 or StackKind.Int64 => Coerce(address, LLVMType.Ptr),
        _ => throw new BadImageFormatException($"{_method} uses a {address.Kind} as an address"),
    };

    private int? TakeAlignment()
    {
        bool unaligned = _unaligned;
        _unaligned = false;
        return unaligned ? 1 : null;
    }

    private bool TakeVolatile()
    {
        bool isVolatile = _volatile;
        _volatile = false;
        return isVolatile;
    }

    private void LoadIndirect(LLVMType type, Extension extension, StackKind kind)
    {
        var address = Address(Pop());
        Value value = _builder.Load(type, address, TakeAlignment(), TakeVolatile());
        if (type is IntegerType { Bits: < 32 })
            value = _builder.Cast(extension == Extension.Sign ? CastOp.SExt : CastOp.ZExt, value, LLVMType.I32);
        Push(value, kind);
    }

    private void StoreIndirect(LLVMType type)
    {
        var value = Pop();
        var address = Address(Pop());
        _builder.Store(Coerce(value, type), address, TakeAlignment(), TakeVolatile());
    }

    /// <summary>Continues in a new block when the condition is false; traps when it's true (where verifiable code can't get to).</summary>
    private void TrapIf(Value condition)
    {
        var continuation = _function.AppendBlock();
        _builder.CondBr(condition, TrapBlock(), continuation);
        _builder.PositionAtEnd(continuation);
    }

    private BasicBlock TrapBlock()
    {
        if (_trap == null)
        {
            var current = _builder.Block!;
            _trap = _function.AppendBlock("trap");
            _builder.PositionAtEnd(_trap);
            _builder.Call(_generator.GetIntrinsic("llvm.trap", new FunctionType(LLVMType.Void, [])), []);
            _builder.Unreachable();
            _builder.PositionAtEnd(current);
        }
        return _trap;
    }
}
