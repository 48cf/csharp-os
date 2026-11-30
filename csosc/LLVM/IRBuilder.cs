using System.Collections.Immutable;

namespace Csosc.LLVM;

/// <summary>Appends instructions to the end of a basic block, naming their results.</summary>
internal sealed class IRBuilder
{
    public BasicBlock? Block { get; private set; }

    public void PositionAtEnd(BasicBlock block) => Block = block;

    public BinaryInstruction Binary(BinaryOp op, Value left, Value right, ArithmeticFlags flags = ArithmeticFlags.None, string? name = null) =>
        Insert(new BinaryInstruction(op, left, right, flags), name);

    public ICmpInstruction ICmp(IntPredicate predicate, Value left, Value right, string? name = null) =>
        Insert(new ICmpInstruction(predicate, left, right), name);

    public FCmpInstruction FCmp(FloatPredicate predicate, Value left, Value right, string? name = null) =>
        Insert(new FCmpInstruction(predicate, left, right), name);

    public CastInstruction Cast(CastOp op, Value value, LLVMType type, string? name = null) =>
        Insert(new CastInstruction(op, value, type), name);

    public AllocaInstruction Alloca(LLVMType type, int? alignment = null, string? name = null, Value? count = null) =>
        Insert(new AllocaInstruction(type, alignment, count), name);

    public LoadInstruction Load(LLVMType type, Value address, int? alignment = null, bool isVolatile = false, string? name = null,
        AtomicOrdering? ordering = null) =>
        Insert(new LoadInstruction(type, address, alignment, isVolatile, ordering), name);

    public StoreInstruction Store(Value value, Value address, int? alignment = null, bool isVolatile = false, AtomicOrdering? ordering = null) =>
        Insert(new StoreInstruction(value, address, alignment, isVolatile, ordering), null);

    public AtomicRMWInstruction AtomicRMW(AtomicRMWOp op, Value address, Value value, AtomicOrdering ordering, string? name = null) =>
        Insert(new AtomicRMWInstruction(op, address, value, ordering), name);

    public CmpXchgInstruction CmpXchg(Value address, Value expected, Value replacement, AtomicOrdering success, AtomicOrdering failure, string? name = null) =>
        Insert(new CmpXchgInstruction(address, expected, replacement, success, failure), name);

    public FenceInstruction Fence(AtomicOrdering ordering) => Insert(new FenceInstruction(ordering), null);

    public GetElementPtrInstruction GetElementPtr(LLVMType sourceElementType, Value address, ImmutableArray<Value> indices,
        bool inBounds = false, string? name = null) =>
        Insert(new GetElementPtrInstruction(sourceElementType, address, indices, inBounds), name);

    public CallInstruction Call(Function function, ImmutableArray<Value> arguments, string? name = null) =>
        Insert(new CallInstruction(function.FunctionType, function, arguments, function.CallingConvention), name);

    public CallInstruction Call(FunctionType type, Value callee, ImmutableArray<Value> arguments,
        CallingConvention callingConvention = CallingConvention.C, string? name = null) =>
        Insert(new CallInstruction(type, callee, arguments, callingConvention), name);

    public InvokeInstruction Invoke(FunctionType type, Value callee, ImmutableArray<Value> arguments, BasicBlock normal, BasicBlock unwind,
        CallingConvention callingConvention = CallingConvention.C, string? name = null) =>
        Insert(new InvokeInstruction(type, callee, arguments, normal, unwind, callingConvention), name);

    public LandingPadInstruction LandingPad(LLVMType type, bool isCleanup, string? name = null) =>
        Insert(new LandingPadInstruction(type, isCleanup), name);

    public ResumeInstruction Resume(Value value) => Insert(new ResumeInstruction(value), null);

    public ExtractValueInstruction ExtractValue(Value aggregate, int index, string? name = null) =>
        Insert(new ExtractValueInstruction(aggregate, index), name);

    public InsertValueInstruction InsertValue(Value aggregate, Value element, int index, string? name = null) =>
        Insert(new InsertValueInstruction(aggregate, element, index), name);

    public SelectInstruction Select(Value condition, Value ifTrue, Value ifFalse, string? name = null) =>
        Insert(new SelectInstruction(condition, ifTrue, ifFalse), name);

    public PhiInstruction Phi(LLVMType type, string? name = null) => Insert(new PhiInstruction(type), name);

    public ReturnInstruction Ret(Value value) => Insert(new ReturnInstruction(value), null);

    public ReturnInstruction RetVoid() => Insert(new ReturnInstruction(null), null);

    public BranchInstruction Br(BasicBlock target) => Insert(new BranchInstruction(target), null);

    public CondBranchInstruction CondBr(Value condition, BasicBlock ifTrue, BasicBlock ifFalse) =>
        Insert(new CondBranchInstruction(condition, ifTrue, ifFalse), null);

    public SwitchInstruction Switch(Value value, BasicBlock defaultTarget) => Insert(new SwitchInstruction(value, defaultTarget), null);

    public UnreachableInstruction Unreachable() => Insert(new UnreachableInstruction(), null);

    private T Insert<T>(T instruction, string? name) where T : Instruction
    {
        var block = Block ?? throw new InvalidOperationException("the builder isn't positioned in a block");
        instruction.Name = name;
        block.Append(instruction);
        return instruction;
    }
}
