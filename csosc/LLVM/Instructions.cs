using System.Collections.Immutable;

namespace Csosc.LLVM;

/// <summary>
/// An instruction. Constructors check their operands' types, so a code generator bug fails where
/// it happens rather than as an LLVM parse error later.
/// </summary>
internal abstract class Instruction(LLVMType type) : LocalValue(type)
{
    public BasicBlock? Parent { get; internal set; }
    public virtual bool IsTerminator => false;

    protected static void Require(bool condition, string message)
    {
        if (!condition)
            throw new ArgumentException(message);
    }
}

internal enum BinaryOp
{
    Add, Sub, Mul, UDiv, SDiv, URem, SRem, Shl, LShr, AShr, And, Or, Xor,
    FAdd, FSub, FMul, FDiv, FRem,
}

[Flags]
internal enum ArithmeticFlags
{
    None = 0,
    /// <summary>nuw: unsigned overflow makes the result poison (add, sub, mul, shl).</summary>
    NoUnsignedWrap = 1,
    /// <summary>nsw: signed overflow makes the result poison (add, sub, mul, shl).</summary>
    NoSignedWrap = 2,
    /// <summary>exact: a remainder, or shifting out a set bit, makes the result poison (udiv, sdiv, lshr, ashr).</summary>
    Exact = 4,
}

internal sealed class BinaryInstruction : Instruction
{
    public BinaryInstruction(BinaryOp op, Value left, Value right, ArithmeticFlags flags = ArithmeticFlags.None) : base(left.Type)
    {
        Require(left.Type.Equals(right.Type), $"{op} of {left.Type} and {right.Type}");
        bool isFloat = op >= BinaryOp.FAdd;
        Require(isFloat ? left.Type is FloatingPointType : left.Type is IntegerType, $"{op} of {left.Type}");
        bool wraps = op is BinaryOp.Add or BinaryOp.Sub or BinaryOp.Mul or BinaryOp.Shl;
        bool exacts = op is BinaryOp.UDiv or BinaryOp.SDiv or BinaryOp.LShr or BinaryOp.AShr;
        Require((flags & (ArithmeticFlags.NoUnsignedWrap | ArithmeticFlags.NoSignedWrap)) == 0 || wraps, $"{op} can't be nuw or nsw");
        Require((flags & ArithmeticFlags.Exact) == 0 || exacts, $"{op} can't be exact");
        Op = op;
        Left = left;
        Right = right;
        Flags = flags;
    }

    public BinaryOp Op { get; }
    public Value Left { get; }
    public Value Right { get; }
    public ArithmeticFlags Flags { get; }
}

internal enum IntPredicate { Eq, Ne, Ugt, Uge, Ult, Ule, Sgt, Sge, Slt, Sle }

/// <summary>Compares two integers or two pointers; gives an i1.</summary>
internal sealed class ICmpInstruction : Instruction
{
    public ICmpInstruction(IntPredicate predicate, Value left, Value right) : base(LLVMType.I1)
    {
        Require(left.Type.Equals(right.Type), $"icmp of {left.Type} and {right.Type}");
        Require(left.Type is IntegerType or PointerType, $"icmp of {left.Type}");
        Predicate = predicate;
        Left = left;
        Right = right;
    }

    public IntPredicate Predicate { get; }
    public Value Left { get; }
    public Value Right { get; }
}

/// <summary>O* predicates are false when either side is NaN, U* ones true.</summary>
internal enum FloatPredicate { False, Oeq, Ogt, Oge, Olt, Ole, One, Ord, Ueq, Ugt, Uge, Ult, Ule, Une, Uno, True }

/// <summary>Compares two floating point values; gives an i1.</summary>
internal sealed class FCmpInstruction : Instruction
{
    public FCmpInstruction(FloatPredicate predicate, Value left, Value right) : base(LLVMType.I1)
    {
        Require(left.Type.Equals(right.Type), $"fcmp of {left.Type} and {right.Type}");
        Require(left.Type is FloatingPointType, $"fcmp of {left.Type}");
        Predicate = predicate;
        Left = left;
        Right = right;
    }

    public FloatPredicate Predicate { get; }
    public Value Left { get; }
    public Value Right { get; }
}

internal enum CastOp { Trunc, ZExt, SExt, FPTrunc, FPExt, FPToUI, FPToSI, UIToFP, SIToFP, PtrToInt, IntToPtr, BitCast }

internal sealed class CastInstruction : Instruction
{
    public CastInstruction(CastOp op, Value value, LLVMType destinationType) : base(destinationType)
    {
        var from = value.Type;
        var to = destinationType;
        bool valid = op switch
        {
            CastOp.Trunc => from is IntegerType f && to is IntegerType t && f.Bits > t.Bits,
            CastOp.ZExt or CastOp.SExt => from is IntegerType f && to is IntegerType t && f.Bits < t.Bits,
            CastOp.FPTrunc => from is FloatingPointType f && to is FloatingPointType t && f.Bits > t.Bits,
            CastOp.FPExt => from is FloatingPointType f && to is FloatingPointType t && f.Bits < t.Bits,
            CastOp.FPToUI or CastOp.FPToSI => from is FloatingPointType && to is IntegerType,
            CastOp.UIToFP or CastOp.SIToFP => from is IntegerType && to is FloatingPointType,
            CastOp.PtrToInt => from is PointerType && to is IntegerType,
            CastOp.IntToPtr => from is IntegerType && to is PointerType,
            // Between same-sized non-aggregate types; LLVM checks the sizes, which depend on the target.
            CastOp.BitCast => from is IntegerType or FloatingPointType or PointerType && to is IntegerType or FloatingPointType or PointerType,
            _ => false,
        };
        Require(valid, $"{op} from {from} to {to}");
        Op = op;
        Operand = value;
    }

    public CastOp Op { get; }
    public Value Operand { get; }
}

/// <summary>Reserves stack space for one AllocatedType in the function's frame; gives its address.</summary>
internal sealed class AllocaInstruction(LLVMType allocatedType, int? alignment = null, Value? count = null) : Instruction(LLVMType.Ptr)
{
    public LLVMType AllocatedType { get; } = allocatedType;
    public int? Alignment { get; } = alignment;
    /// <summary>How many of AllocatedType: null for one (a fixed-size alloca, as in the entry block).</summary>
    public Value? Count { get; } = count;
}

/// <summary>How an atomic access orders the memory accesses around it, with other threads' (LLVM's orderings).</summary>
internal enum AtomicOrdering
{
    /// <summary>Atomic, but ordering nothing else.</summary>
    Monotonic,
    /// <summary>Nothing after it (in this thread) happens before it: for loads, taking a lock.</summary>
    Acquire,
    /// <summary>Nothing before it happens after it: for stores, releasing a lock.</summary>
    Release,
    /// <summary>Both: for read-modify-writes.</summary>
    AcquireRelease,
    /// <summary>Acquire and release, and in one order every thread agrees on with the other such accesses.</summary>
    SequentiallyConsistent,
}

/// <summary>What an atomicrmw does to the memory, with the value.</summary>
internal enum AtomicRMWOp
{
    Xchg, Add, Sub, And, Nand, Or, Xor, Max, Min, UMax, UMin,
}

/// <summary>An instruction that may be atomic: then it needs an alignment, the type's size at least.</summary>
internal abstract class MemoryInstruction(LLVMType type) : Instruction(type)
{
    /// <summary>The natural alignment of an atomic access to the type: its size, for the integers and pointers atomics take.</summary>
    protected static int AtomicAlignment(LLVMType type) => type switch
    {
        IntegerType integer when integer.Bits is 8 or 16 or 32 or 64 or 128 => integer.Bits / 8,
        PointerType => 8,
        _ => throw new ArgumentException($"an atomic access to a {type}"),
    };
}

internal sealed class LoadInstruction : MemoryInstruction
{
    public LoadInstruction(LLVMType type, Value address, int? alignment = null, bool isVolatile = false, AtomicOrdering? ordering = null)
        : base(type)
    {
        Require(address.Type is PointerType, $"load from a {address.Type}");
        Require(type is not (VoidType or LabelType or FunctionType), $"load of a {type}");
        Require(ordering is not (AtomicOrdering.Release or AtomicOrdering.AcquireRelease), $"a load with {ordering} ordering");
        Address = address;
        Alignment = ordering != null ? alignment ?? AtomicAlignment(type) : alignment;
        IsVolatile = isVolatile;
        Ordering = ordering;
    }

    public Value Address { get; }
    public int? Alignment { get; }
    /// <summary>Never removed, merged or reordered with other volatile accesses: for memory-mapped I/O.</summary>
    public bool IsVolatile { get; }
    /// <summary>If it's atomic, how it orders the accesses around it.</summary>
    public AtomicOrdering? Ordering { get; }
}

internal sealed class StoreInstruction : MemoryInstruction
{
    public StoreInstruction(Value value, Value address, int? alignment = null, bool isVolatile = false, AtomicOrdering? ordering = null)
        : base(LLVMType.Void)
    {
        Require(address.Type is PointerType, $"store to a {address.Type}");
        Require(value.Type is not (VoidType or LabelType or FunctionType), $"store of a {value.Type}");
        Require(ordering is not (AtomicOrdering.Acquire or AtomicOrdering.AcquireRelease), $"a store with {ordering} ordering");
        StoredValue = value;
        Address = address;
        Alignment = ordering != null ? alignment ?? AtomicAlignment(value.Type) : alignment;
        IsVolatile = isVolatile;
        Ordering = ordering;
    }

    public Value StoredValue { get; }
    public Value Address { get; }
    public int? Alignment { get; }
    public bool IsVolatile { get; }
    /// <summary>If it's atomic, how it orders the accesses around it.</summary>
    public AtomicOrdering? Ordering { get; }
}

/// <summary>Atomically reads the memory, writes it what the operation makes of it and the value, and gives what it read.</summary>
internal sealed class AtomicRMWInstruction : MemoryInstruction
{
    public AtomicRMWInstruction(AtomicRMWOp op, Value address, Value value, AtomicOrdering ordering) : base(value.Type)
    {
        Require(address.Type is PointerType, $"atomicrmw on a {address.Type}");
        Require(value.Type is IntegerType || (op == AtomicRMWOp.Xchg && value.Type is PointerType), $"atomicrmw {op} of a {value.Type}");
        Op = op;
        Address = address;
        Operand = value;
        Ordering = ordering;
        Alignment = AtomicAlignment(value.Type);
    }

    public AtomicRMWOp Op { get; }
    public Value Address { get; }
    public Value Operand { get; }
    public AtomicOrdering Ordering { get; }
    public int Alignment { get; }
}

/// <summary>
/// Atomically compares the memory with Expected, and writes it Replacement if they're equal:
/// gives { what it read, whether it wrote }.
/// </summary>
internal sealed class CmpXchgInstruction : MemoryInstruction
{
    public CmpXchgInstruction(Value address, Value expected, Value replacement, AtomicOrdering success, AtomicOrdering failure)
        : base(new StructType([expected.Type, LLVMType.I1]))
    {
        Require(address.Type is PointerType, $"cmpxchg on a {address.Type}");
        Require(expected.Type is IntegerType or PointerType, $"cmpxchg of a {expected.Type}");
        Require(expected.Type.Equals(replacement.Type), $"cmpxchg of a {expected.Type} with a {replacement.Type}");
        Require(success != AtomicOrdering.Monotonic || failure == AtomicOrdering.Monotonic, "cmpxchg failing with a stronger ordering than succeeding");
        Require(failure is not (AtomicOrdering.Release or AtomicOrdering.AcquireRelease), $"cmpxchg failing with {failure} ordering");
        Address = address;
        Expected = expected;
        Replacement = replacement;
        SuccessOrdering = success;
        FailureOrdering = failure;
        Alignment = AtomicAlignment(expected.Type);
    }

    public Value Address { get; }
    public Value Expected { get; }
    public Value Replacement { get; }
    public AtomicOrdering SuccessOrdering { get; }
    public AtomicOrdering FailureOrdering { get; }
    public int Alignment { get; }
}

/// <summary>Orders the memory accesses before it and after it, as an atomic access with the ordering would.</summary>
internal sealed class FenceInstruction : Instruction
{
    public FenceInstruction(AtomicOrdering ordering) : base(LLVMType.Void)
    {
        Require(ordering != AtomicOrdering.Monotonic, "a monotonic fence");
        Ordering = ordering;
    }

    public AtomicOrdering Ordering { get; }
}

/// <summary>
/// Address arithmetic: Address + the offset that Indices select within SourceElementType (the
/// first index steps over whole SourceElementTypes, the rest go into struct fields and array
/// elements). Never touches memory.
/// </summary>
internal sealed class GetElementPtrInstruction : Instruction
{
    public GetElementPtrInstruction(LLVMType sourceElementType, Value address, ImmutableArray<Value> indices, bool inBounds = false)
        : base(LLVMType.Ptr)
    {
        Require(address.Type is PointerType, $"getelementptr on a {address.Type}");
        Require(indices.Length > 0, "getelementptr without indices");
        Require(indices.All(i => i.Type is IntegerType), "getelementptr with a non-integer index");
        SourceElementType = sourceElementType;
        Address = address;
        Indices = indices;
        InBounds = inBounds;
    }

    public LLVMType SourceElementType { get; }
    public Value Address { get; }
    public ImmutableArray<Value> Indices { get; }
    /// <summary>The result stays within the object Address points into (else it's poison).</summary>
    public bool InBounds { get; }
}

/// <summary>What call and invoke have in common: the callee, its type and the arguments.</summary>
internal abstract class CallBase : Instruction
{
    protected CallBase(FunctionType functionType, Value callee, ImmutableArray<Value> arguments, CallingConvention callingConvention)
        : base(functionType.ReturnType)
    {
        Require(callee.Type is PointerType, $"call through a {callee.Type}");
        var parameters = functionType.ParameterTypes;
        Require(functionType.IsVarArg ? arguments.Length >= parameters.Length : arguments.Length == parameters.Length,
            $"{arguments.Length} arguments for a {functionType}");
        for (int i = 0; i < parameters.Length; i++)
            Require(arguments[i].Type.Equals(parameters[i]), $"argument {i} is a {arguments[i].Type}, but {functionType} takes a {parameters[i]}");
        FunctionType = functionType;
        Callee = callee;
        Arguments = arguments;
        CallingConvention = callingConvention;
        ArgumentAttributes = new List<string>[arguments.Length];
        for (int i = 0; i < arguments.Length; i++)
            ArgumentAttributes[i] = [];
    }

    public FunctionType FunctionType { get; }
    /// <summary>A Function, a function pointer, or (for call) InlineAsm.</summary>
    public Value Callee { get; }
    public ImmutableArray<Value> Arguments { get; }
    public CallingConvention CallingConvention { get; }
    /// <summary>Call site attributes, in IR spelling: nounwind, noreturn, ...</summary>
    public List<string> Attributes { get; } = [];
    /// <summary>
    /// Each argument's attributes, in IR spelling (sret(T), zeroext, ...). They must say what the
    /// callee's parameters do where the ABI depends on it: an indirect call has no callee for LLVM
    /// to look at (on AArch64, a struct return's pointer goes in x8 only if it's sret).
    /// </summary>
    public List<string>[] ArgumentAttributes { get; }
    /// <summary>The return value's attributes (zeroext, signext), likewise.</summary>
    public List<string> ReturnAttributes { get; } = [];
}

internal sealed class CallInstruction(FunctionType functionType, Value callee, ImmutableArray<Value> arguments,
    CallingConvention callingConvention = CallingConvention.C) : CallBase(functionType, callee, arguments, callingConvention);

/// <summary>
/// A call that continues at Normal when the callee returns, and at Unwind (a block starting with
/// a landingpad) when an exception unwinds out of it.
/// </summary>
internal sealed class InvokeInstruction : CallBase
{
    public InvokeInstruction(FunctionType functionType, Value callee, ImmutableArray<Value> arguments, BasicBlock normal, BasicBlock unwind,
        CallingConvention callingConvention = CallingConvention.C) : base(functionType, callee, arguments, callingConvention)
    {
        Require(callee is not InlineAsm, "invoke of inline assembly");
        Normal = normal;
        Unwind = unwind;
    }

    public BasicBlock Normal { get; }
    public BasicBlock Unwind { get; }
    public override bool IsTerminator => true;
}

/// <summary>
/// The first instruction of a block an invoke unwinds to: gives the exception and a selector,
/// which the personality function sets. Its clauses tell the personality whether this frame
/// will catch the exception: a catch clause names a type it catches (null for any), and with
/// cleanup it has code to run even if it doesn't catch.
/// </summary>
internal sealed class LandingPadInstruction(LLVMType type, bool isCleanup) : Instruction(type)
{
    private readonly List<Constant> _catches = [];

    public bool IsCleanup { get; } = isCleanup;
    public IReadOnlyList<Constant> Catches => _catches;

    public void AddCatch(Constant typeInfo)
    {
        Require(typeInfo.Type is PointerType, $"a landingpad catch clause of a {typeInfo.Type}");
        _catches.Add(typeInfo);
    }
}

/// <summary>Goes on unwinding with the exception a landingpad gave (a value of the landingpad's type).</summary>
internal sealed class ResumeInstruction(Value value) : Instruction(LLVMType.Void)
{
    public Value ResumedValue { get; } = value;
    public override bool IsTerminator => true;
}

/// <summary>An element of a struct value.</summary>
internal sealed class ExtractValueInstruction : Instruction
{
    public ExtractValueInstruction(Value aggregate, int index) : base(ElementType(aggregate.Type, index))
    {
        Aggregate = aggregate;
        Index = index;
    }

    public Value Aggregate { get; }
    public int Index { get; }

    internal static LLVMType ElementType(LLVMType type, int index)
    {
        var elements = type switch
        {
            StructType s => s.Elements,
            NamedStructType { Elements: { } e } => e,
            _ => throw new ArgumentException($"extractvalue or insertvalue on a {type}"),
        };
        Require(index >= 0 && index < elements.Length, $"element {index} of a {type}");
        return elements[index];
    }
}

/// <summary>A struct value with one element replaced.</summary>
internal sealed class InsertValueInstruction : Instruction
{
    public InsertValueInstruction(Value aggregate, Value element, int index) : base(aggregate.Type)
    {
        var elementType = ExtractValueInstruction.ElementType(aggregate.Type, index);
        Require(element.Type.Equals(elementType), $"inserting a {element.Type} as element {index} of a {aggregate.Type}");
        Aggregate = aggregate;
        Element = element;
        Index = index;
    }

    public Value Aggregate { get; }
    public Value Element { get; }
    public int Index { get; }
}

internal sealed class SelectInstruction : Instruction
{
    public SelectInstruction(Value condition, Value ifTrue, Value ifFalse) : base(ifTrue.Type)
    {
        Require(condition.Type.Equals(LLVMType.I1), $"select on a {condition.Type}");
        Require(ifTrue.Type.Equals(ifFalse.Type), $"select between {ifTrue.Type} and {ifFalse.Type}");
        Condition = condition;
        IfTrue = ifTrue;
        IfFalse = ifFalse;
    }

    public Value Condition { get; }
    public Value IfTrue { get; }
    public Value IfFalse { get; }
}

/// <summary>Picks a value by which predecessor block control came from. Phis come first in their block.</summary>
internal sealed class PhiInstruction(LLVMType type) : Instruction(type)
{
    private readonly List<(Value Value, BasicBlock Block)> _incoming = [];

    public IReadOnlyList<(Value Value, BasicBlock Block)> Incoming => _incoming;

    public void AddIncoming(Value value, BasicBlock block)
    {
        Require(value.Type.Equals(Type), $"a {value.Type} incoming to a {Type} phi");
        _incoming.Add((value, block));
    }
}

internal sealed class ReturnInstruction : Instruction
{
    /// <summary>Value is null for ret void.</summary>
    public ReturnInstruction(Value? value) : base(LLVMType.Void) => ReturnValue = value;

    public Value? ReturnValue { get; }
    public override bool IsTerminator => true;
}

internal sealed class BranchInstruction(BasicBlock target) : Instruction(LLVMType.Void)
{
    public BasicBlock Target { get; } = target;
    public override bool IsTerminator => true;
}

internal sealed class CondBranchInstruction : Instruction
{
    public CondBranchInstruction(Value condition, BasicBlock ifTrue, BasicBlock ifFalse) : base(LLVMType.Void)
    {
        Require(condition.Type.Equals(LLVMType.I1), $"conditional branch on a {condition.Type}");
        Condition = condition;
        IfTrue = ifTrue;
        IfFalse = ifFalse;
    }

    public Value Condition { get; }
    public BasicBlock IfTrue { get; }
    public BasicBlock IfFalse { get; }
    public override bool IsTerminator => true;
}

internal sealed class SwitchInstruction : Instruction
{
    private readonly List<(ConstantInt Value, BasicBlock Target)> _cases = [];

    public SwitchInstruction(Value value, BasicBlock defaultTarget) : base(LLVMType.Void)
    {
        Require(value.Type is IntegerType, $"switch on a {value.Type}");
        Operand = value;
        DefaultTarget = defaultTarget;
    }

    public Value Operand { get; }
    public BasicBlock DefaultTarget { get; }
    public IReadOnlyList<(ConstantInt Value, BasicBlock Target)> Cases => _cases;
    public override bool IsTerminator => true;

    public void AddCase(ConstantInt value, BasicBlock target)
    {
        Require(value.Type.Equals(Operand.Type), $"a {value.Type} case in a switch on {Operand.Type}");
        Require(_cases.All(c => c.Value.Value != value.Value), $"duplicate switch case {value.Value}");
        _cases.Add((value, target));
    }
}

internal sealed class UnreachableInstruction() : Instruction(LLVMType.Void)
{
    public override bool IsTerminator => true;
}
