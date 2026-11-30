using System.Collections.Immutable;
using System.Reflection.Metadata;
using Csosc.Compilation;
using Csosc.LLVM;
using TypeDesc = Csosc.TypeSystem.TypeDesc;

namespace Csosc.CodeGen;

/// <summary>
/// Exception handling: try blocks and their clauses, landing pads, and the checks that throw
/// the exceptions .NET's instructions do (null, division by zero, array bounds, ...).
/// </summary>
/// <remarks>
/// <para>
/// Calls inside a try block are invokes, which unwind to the try block's landing pad when the
/// callee throws. The landing pad's clauses are only for the unwinder's first phase, which asks
/// the personality routine whether this frame will catch the exception: they name the type of
/// each catch clause of the try block and of the try blocks around it, null (any exception) for
/// a filter, whose answer is only known once it has run, and cleanup if any has a finally or
/// fault block.
/// </para>
/// <para>
/// The landing pad does .NET's dispatch in plain code: for each clause in order, from the
/// innermost try block out, a catch clause checks the exception's type and enters its handler
/// with the exception on the stack; a filter runs, then enters its handler or goes on; a
/// finally or fault block runs, then goes on. Past the last clause, unwinding resumes. If a
/// filter rejected the exception, the first phase was wrong to stop at this frame, so the
/// exception is thrown again instead, which searches on from here.
/// </para>
/// </remarks>
internal sealed partial class MethodCompiler
{
    /// <summary>The landingpad instruction's type: the exception (its UnwindException) and a selector.</summary>
    private static readonly StructType LandingPadType = new([LLVMType.Ptr, LLVMType.I32]);

    private readonly List<Clause> _clauses = [];
    private readonly List<TryBlock> _tryBlocks = [];
    // Code generated once the IL is translated: landing pads and the dispatch they go to.
    private readonly Queue<Action> _pending = new();
    private readonly Dictionary<(TryBlock, int), BasicBlock> _dispatchBlocks = [];
    // The blocks that call a throw helper: one per exception and place (try block or filter).
    private readonly Dictionary<(ThrowKind, object?), BasicBlock> _throwBlocks = [];
    // Where the instruction being translated is: in a filter (where an escaping exception just
    // makes the filter reject), else in the innermost try block around it, if any.
    private Clause? _filter;
    private TryBlock? _try;
    // Values that can't be null, so need no null check: new objects, and `this` in a class.
    private readonly HashSet<Value> _nonNull = [];
    private bool _thisIsNonNull;

    /// <summary>One exception clause of the method: a try block's catch, filter, finally or fault handler.</summary>
    private sealed class Clause(ExceptionRegion region, TypeDesc? catchType)
    {
        public ExceptionRegionKind Kind { get; } = region.Kind;
        public int TryStart { get; } = region.TryOffset;
        public int TryEnd { get; } = region.TryOffset + region.TryLength;
        public int HandlerStart { get; } = region.HandlerOffset;
        public int HandlerEnd { get; } = region.HandlerOffset + region.HandlerLength;
        /// <summary>For a filter, where the filter's code starts (it runs up to the handler).</summary>
        public int FilterStart { get; } = region.FilterOffset;
        public TypeDesc? CatchType { get; } = catchType;
        public TryBlock Try { get; set; } = null!;
        /// <summary>Its place among its try block's clauses.</summary>
        public int Index { get; set; }

        // A finally or fault block is entered with the number of where to go on to afterwards
        // (one of Continuations) in Next; its endfinally switches on it.
        public AllocaInstruction? Next { get; set; }
        public List<BasicBlock> Continuations { get; } = [];
        public List<SwitchInstruction> EndFinallys { get; } = [];

        /// <summary>For a filter: where calls in it unwind to, to reject the exception.</summary>
        public BasicBlock? FilterLandingPad { get; set; }

        public bool TryContains(int offset) => offset >= TryStart && offset < TryEnd;
        public bool HandlerContains(int offset) => offset >= HandlerStart && offset < HandlerEnd;
        public bool FilterContains(int offset) => Kind == ExceptionRegionKind.Filter && offset >= FilterStart && offset < HandlerStart;
    }

    /// <summary>A protected range of IL and its clauses, in order. It has one landing pad.</summary>
    private sealed class TryBlock(int start, int end, AllocaInstruction exception)
    {
        public int Start { get; } = start;
        public int End { get; } = end;
        public List<Clause> Clauses { get; } = [];
        /// <summary>The innermost try block around this one, if any.</summary>
        public TryBlock? Parent { get; set; }
        /// <summary>The exception being dispatched through the try block's clauses (and in its catch handlers, the one caught).</summary>
        public AllocaInstruction Exception { get; } = exception;
        public BasicBlock? LandingPad { get; set; }

        public bool Contains(int offset) => offset >= Start && offset < End;
        public bool Contains(TryBlock other) => other != this && Start <= other.Start && other.End <= End;
    }

    /// <summary>Reads the method's exception clauses, grouping them into try blocks.</summary>
    private void ReadExceptionRegions(MethodBodyBlock body)
    {
        // Metadata lists them innermost first.
        foreach (var region in body.ExceptionRegions)
        {
            var clause = new Clause(region, region.Kind == ExceptionRegionKind.Catch ? _method.Module.ResolveType(region.CatchType, _method.GenericContext) : null);
            if (clause.Kind is ExceptionRegionKind.Finally or ExceptionRegionKind.Fault)
                clause.Next = EntryAlloca(LLVMType.I32, $"finally{_clauses.Count}.next");
            var tryBlock = _tryBlocks.FirstOrDefault(t => t.Start == clause.TryStart && t.End == clause.TryEnd);
            if (tryBlock == null)
            {
                tryBlock = new TryBlock(clause.TryStart, clause.TryEnd, EntryAlloca(LLVMType.Ptr, $"try{_tryBlocks.Count}.exception"));
                _tryBlocks.Add(tryBlock);
            }
            clause.Try = tryBlock;
            clause.Index = tryBlock.Clauses.Count;
            tryBlock.Clauses.Add(clause);
            _clauses.Add(clause);
            if (clause.Kind == ExceptionRegionKind.Filter && _tryBlocks.Any(t => t.Start >= clause.FilterStart && t.Start < clause.HandlerStart))
                throw new NotSupportedException($"try blocks inside a filter (in {_method})");
        }
        // Outer try blocks come after inner ones, so the first that contains one is its parent.
        for (int i = 0; i < _tryBlocks.Count; i++)
            _tryBlocks[i].Parent = _tryBlocks.Skip(i + 1).FirstOrDefault(t => t.Contains(_tryBlocks[i]));

        foreach (var clause in _clauses)
        {
            _blockStarts.Add(clause.HandlerStart);
            if (clause.Kind == ExceptionRegionKind.Filter)
                _blockStarts.Add(clause.FilterStart);
        }
    }

    /// <summary>Notes where the instruction at the offset is, for the calls and checks it emits.</summary>
    private void EnterInstruction(int offset)
    {
        _filter = _clauses.FirstOrDefault(c => c.FilterContains(offset));
        _try = _filter == null ? _tryBlocks.FirstOrDefault(t => t.Contains(offset)) : null;
    }

    /// <summary>Generates the landing pads and dispatch the translated code needs, and the IL blocks that reaches, until there's nothing left.</summary>
    private void TranslateAll()
    {
        while (true)
        {
            while (_worklist.TryDequeue(out var block))
                Translate(block);
            if (!_pending.TryDequeue(out var generate))
                return;
            _stack.Clear();
            _filter = null;
            _try = null;
            generate();
        }
    }

    /// <summary>
    /// Calls the function. Inside a try block or filter, that's an invoke, which goes to its
    /// landing pad if the callee throws; the builder then continues in a new block.
    /// </summary>
    private Value EmitCall(FunctionType type, Value callee, ImmutableArray<Value> arguments)
    {
        if (UnwindDestination() is not { } landingPad)
            return _builder.Call(type, callee, arguments);
        var normal = _function.AppendBlock();
        var invoke = _builder.Invoke(type, callee, arguments, normal, landingPad);
        _builder.PositionAtEnd(normal);
        return invoke;
    }

    private Value EmitCall(Function function, ImmutableArray<Value> arguments) => EmitCall(function.FunctionType, function, arguments);

    /// <summary>The landing pad for calls here: a filter's, or the innermost try block's. Null outside any.</summary>
    private BasicBlock? UnwindDestination()
    {
        if (_filter is { } filter)
        {
            if (filter.FilterLandingPad == null)
            {
                filter.FilterLandingPad = _function.AppendBlock("filter.unwind");
                _pending.Enqueue(() => GenerateFilterLandingPad(filter));
            }
            return filter.FilterLandingPad;
        }
        if (_try is { } tryBlock)
        {
            if (tryBlock.LandingPad == null)
            {
                tryBlock.LandingPad = _function.AppendBlock($"try{_tryBlocks.IndexOf(tryBlock)}.unwind");
                _pending.Enqueue(() => GenerateLandingPad(tryBlock));
            }
            return tryBlock.LandingPad;
        }
        return null;
    }

    private void GenerateLandingPad(TryBlock tryBlock)
    {
        _function.Personality ??= _generator.GetFunction(_generator.Runtime.Personality($"exception handling in {_method}"));
        var clauses = new List<Clause>();
        for (var t = tryBlock; t != null; t = t.Parent)
            clauses.AddRange(t.Clauses);

        _builder.PositionAtEnd(tryBlock.LandingPad!);
        var landingPad = _builder.LandingPad(LandingPadType, clauses.Any(c => c.Kind is ExceptionRegionKind.Finally or ExceptionRegionKind.Fault), "landingpad");
        var objectType = _generator.Context.GetWellKnownType("System", "Object");
        foreach (var clause in clauses)
        {
            // catch (object) and filters: any exception (after which the rest don't matter).
            if (clause.Kind == ExceptionRegionKind.Filter || (clause.Kind == ExceptionRegionKind.Catch && clause.CatchType == objectType))
            {
                landingPad.AddCatch(new ConstantNull(LLVMType.Ptr));
                break;
            }
            if (clause.Kind == ExceptionRegionKind.Catch)
                landingPad.AddCatch(_generator.GetTypeInfo(CatchTarget(clause.CatchType!)));
        }
        var header = _builder.ExtractValue(landingPad, 0, "unwind.exception");
        var exception = _builder.GetElementPtr(LLVMType.I8, header, [ConstantInt.Get(_types.NativeInt, -_generator.ExceptionHeaderOffset())], name: "exception");
        _builder.Store(exception, tryBlock.Exception);
        _builder.Br(Dispatch(tryBlock, 0));
    }

    /// <summary>A filter's landing pad: an exception escaping the filter means no, so dispatch goes on with the next clause.</summary>
    private void GenerateFilterLandingPad(Clause filter)
    {
        _function.Personality ??= _generator.GetFunction(_generator.Runtime.Personality($"exception handling in {_method}"));
        _builder.PositionAtEnd(filter.FilterLandingPad!);
        _builder.LandingPad(LandingPadType, isCleanup: false).AddCatch(new ConstantNull(LLVMType.Ptr));
        _builder.Br(Dispatch(filter.Try, filter.Index + 1));
    }

    /// <summary>The block that tries the try block's index'th clause (and the ones after it) on its exception.</summary>
    private BasicBlock Dispatch(TryBlock tryBlock, int index)
    {
        if (!_dispatchBlocks.TryGetValue((tryBlock, index), out var block))
        {
            block = _function.AppendBlock($"try{_tryBlocks.IndexOf(tryBlock)}.dispatch{index}");
            _dispatchBlocks[(tryBlock, index)] = block;
            _pending.Enqueue(() => GenerateDispatch(tryBlock, index, block));
        }
        return block;
    }

    private void GenerateDispatch(TryBlock tryBlock, int index, BasicBlock block)
    {
        _builder.PositionAtEnd(block);
        if (index == tryBlock.Clauses.Count)
        {
            // No clause of this try block caught it: on to the one around it, or out of the function.
            var exception = _builder.Load(LLVMType.Ptr, tryBlock.Exception);
            if (tryBlock.Parent is { } parent)
            {
                _builder.Store(exception, parent.Exception);
                _builder.Br(Dispatch(parent, 0));
            }
            else if (_clauses.Any(c => c.Kind == ExceptionRegionKind.Filter && (c.Try == tryBlock || tryBlock.Contains(c.Try))))
            {
                // A filter may have rejected it, after the first phase picked this frame for it.
                _builder.Call(_generator.GetFunction(_generator.Runtime.Throw($"the filter in {_method}")), [exception]);
                _builder.Unreachable();
            }
            else
            {
                var header = _builder.GetElementPtr(LLVMType.I8, exception, [ConstantInt.Get(_types.NativeInt, _generator.ExceptionHeaderOffset())]);
                _builder.Resume(_builder.InsertValue(new Poison(LandingPadType), header, 0));
            }
            return;
        }

        var clause = tryBlock.Clauses[index];
        switch (clause.Kind)
        {
            case ExceptionRegionKind.Catch when clause.CatchType == _generator.Context.GetWellKnownType("System", "Object"):
                EnterHandler(clause, clause.HandlerStart);
                break;
            case ExceptionRegionKind.Catch:
            {
                var exception = _builder.Load(LLVMType.Ptr, tryBlock.Exception);
                var matches = _builder.ICmp(IntPredicate.Ne, IsInstanceOf(exception, CatchTarget(clause.CatchType!)), new ConstantNull(LLVMType.Ptr));
                var handler = _function.AppendBlock($"try{_tryBlocks.IndexOf(tryBlock)}.catch{index}");
                _builder.CondBr(matches, handler, Dispatch(tryBlock, index + 1));
                _builder.PositionAtEnd(handler);
                EnterHandler(clause, clause.HandlerStart);
                break;
            }
            case ExceptionRegionKind.Filter:
                EnterHandler(clause, clause.FilterStart);
                break;
            default: // finally, fault
                _builder.Br(EnterFinally(clause, Dispatch(tryBlock, index + 1)));
                break;
        }
    }

    /// <summary>Goes to a catch handler (or filter) at the offset, with the exception on the stack.</summary>
    private void EnterHandler(Clause clause, int offset)
    {
        _stack.Clear();
        Push(_builder.Load(LLVMType.Ptr, clause.Try.Exception), StackKind.Ref);
        _builder.Br(Successor(offset));
        _stack.Clear();
    }

    /// <summary>
    /// A block that enters the finally (or fault) block with Next set to go on to the
    /// continuation afterwards.
    /// </summary>
    private BasicBlock EnterFinally(Clause clause, BasicBlock continuation)
    {
        int number = clause.Continuations.IndexOf(continuation);
        if (number < 0)
        {
            number = clause.Continuations.Count;
            clause.Continuations.Add(continuation);
            foreach (var endFinally in clause.EndFinallys)
                endFinally.AddCase(ConstantInt.Get(LLVMType.I32, number), continuation);
        }

        var current = _builder.Block;
        var enter = _function.AppendBlock();
        _builder.PositionAtEnd(enter);
        _builder.Store(ConstantInt.Get(LLVMType.I32, number), clause.Next!);
        _builder.Br(Successor(clause.HandlerStart));
        if (current != null)
            _builder.PositionAtEnd(current);
        return enter;
    }

    /// <summary>
    /// Where leave goes to reach target: through each finally block it exits (innermost first),
    /// then the target. (Fault blocks only run for exceptions.)
    /// </summary>
    private BasicBlock LeaveThrough(List<Clause> exited, int index, int target) =>
        index == exited.Count ? Successor(target) : EnterFinally(exited[index], LeaveThrough(exited, index + 1, target));

    /// <summary>Translates the instructions of exception handling; returns whether it ended the block.</summary>
    private bool TranslateExceptionInstruction(string name, int offset, object? operand)
    {
        switch (name)
        {
            case "throw":
                EmitCall(_generator.GetFunction(_generator.Runtime.Throw($"throw in {_method}")), [Coerce(Pop(), LLVMType.Ptr)]);
                _builder.Unreachable();
                return true;
            case "rethrow":
            {
                // The innermost catch handler's exception: metadata lists clauses innermost first.
                var handler = _clauses.FirstOrDefault(c => c.Kind is ExceptionRegionKind.Catch or ExceptionRegionKind.Filter && c.HandlerContains(offset))
                    ?? throw new BadImageFormatException($"rethrow outside a catch handler in {_method}");
                var exception = _builder.Load(LLVMType.Ptr, handler.Try.Exception);
                EmitCall(_generator.GetFunction(_generator.Runtime.Throw($"rethrow in {_method}")), [exception]);
                _builder.Unreachable();
                return true;
            }
            case "leave" or "leave.s":
            {
                int target = (int)operand!;
                _stack.Clear(); // leave empties the evaluation stack
                var exited = _clauses.Where(c => c.Kind == ExceptionRegionKind.Finally && c.TryContains(offset) && !c.TryContains(target)).ToList();
                _builder.Br(LeaveThrough(exited, 0, target));
                return true;
            }
            case "endfinally": // also endfault
            {
                var clause = _clauses.FirstOrDefault(c => c.Kind is ExceptionRegionKind.Finally or ExceptionRegionKind.Fault && c.HandlerContains(offset))
                    ?? throw new BadImageFormatException($"endfinally outside a finally or fault block in {_method}");
                var unreachable = _function.AppendBlock();
                var current = _builder.Block!;
                _builder.PositionAtEnd(unreachable);
                _builder.Unreachable();
                _builder.PositionAtEnd(current);
                var endFinally = _builder.Switch(_builder.Load(LLVMType.I32, clause.Next!), unreachable);
                for (int i = 0; i < clause.Continuations.Count; i++)
                    endFinally.AddCase(ConstantInt.Get(LLVMType.I32, i), clause.Continuations[i]);
                clause.EndFinallys.Add(endFinally);
                return true;
            }
            case "endfilter":
            {
                var filter = _clauses.FirstOrDefault(c => c.FilterContains(offset))
                    ?? throw new BadImageFormatException($"endfilter outside a filter in {_method}");
                var accepts = _builder.ICmp(IntPredicate.Ne, Coerce(Pop(), LLVMType.I32), ConstantInt.Get(LLVMType.I32, 0));
                var accepted = _function.AppendBlock("filter.accepted");
                _builder.CondBr(accepts, accepted, Dispatch(filter.Try, filter.Index + 1));
                _builder.PositionAtEnd(accepted);
                EnterHandler(filter, filter.HandlerStart);
                return true;
            }
            default:
                throw new InvalidOperationException($"{name} isn't an exception handling instruction");
        }
    }

    /// <summary>What a catch clause's type is checked against: as for isinst.</summary>
    private TypeDesc CatchTarget(TypeDesc type) => CastTarget(type, "catch");

    /// <summary>Continues in a new block when the condition is false; throws the exception when it's true.</summary>
    private void ThrowIf(Value condition, ThrowKind kind)
    {
        var continuation = _function.AppendBlock();
        _builder.CondBr(condition, ThrowBlock(kind), continuation);
        _builder.PositionAtEnd(continuation);
    }

    /// <summary>A block that throws the exception, where the current instruction is (so it unwinds to the same landing pad).</summary>
    private BasicBlock ThrowBlock(ThrowKind kind)
    {
        var key = (kind, (object?)_filter ?? _try);
        if (!_throwBlocks.TryGetValue(key, out var block))
        {
            var current = _builder.Block!;
            block = _function.AppendBlock($"throw.{kind}");
            _builder.PositionAtEnd(block);
            EmitCall(_generator.GetFunction(_generator.Runtime.ThrowHelper(kind, $"{_method}")), []);
            _builder.Unreachable();
            _builder.PositionAtEnd(current);
            _throwBlocks[key] = block;
        }
        return block;
    }

    /// <summary>Throws NullReferenceException if the object reference is null (unless it can't be).</summary>
    private void NullCheck(StackValue instance)
    {
        if (instance.Kind != StackKind.Ref || instance.Value is GlobalValue || _nonNull.Contains(instance.Value))
            return;
        ThrowIf(_builder.ICmp(IntPredicate.Eq, instance.Value, new ConstantNull(LLVMType.Ptr)), ThrowKind.NullReference);
    }

    /// <summary>
    /// Whether `this` can be taken to be non-null: in a class's instance method that never
    /// changes it, since callers check (callvirt) before calling.
    /// </summary>
    private bool ThisIsNonNull() =>
        !_method.IsStatic && !_method.OwningType.IsValueType
        && !_il.Any(i => i.OpCode.Name is "starg" or "starg.s" or "ldarga" or "ldarga.s" && i.Operand is 0);
}
