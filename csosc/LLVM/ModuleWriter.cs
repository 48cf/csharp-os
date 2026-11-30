using System.Text;

namespace Csosc.LLVM;

/// <summary>Writes a Module as LLVM IR text (.ll). The only place that knows the IR's syntax.</summary>
internal sealed class ModuleWriter
{
    private readonly TextWriter _out;
    // The spelling (%name or %N) of each local value of the function being written.
    private readonly Dictionary<LocalValue, string> _locals = [];

    private ModuleWriter(TextWriter output) => _out = output;

    public static void Write(Module module, TextWriter output) => new ModuleWriter(output).Module(module);

    public static string Write(Module module)
    {
        var text = new StringWriter();
        Write(module, text);
        return text.ToString();
    }

    private void Module(Module module)
    {
        if (module.SourceFileName != null)
            _out.WriteLine($"source_filename = \"{Escape(module.SourceFileName)}\"");
        if (module.DataLayout != null)
            _out.WriteLine($"target datalayout = \"{Escape(module.DataLayout)}\"");
        if (module.TargetTriple != null)
            _out.WriteLine($"target triple = \"{Escape(module.TargetTriple)}\"");

        Section(module.NamedStructs, type => _out.WriteLine(
            $"{type} = type {(type.Elements is { } elements ? StructType.FormatBody(elements, type.Packed) : "opaque")}"));
        Section(module.GlobalVariables, GlobalVariable);
        foreach (var function in module.Functions)
        {
            _out.WriteLine();
            Function(function);
        }
    }

    private void Section<T>(IEnumerable<T> items, Action<T> write)
    {
        bool first = true;
        foreach (var item in items)
        {
            if (first)
                _out.WriteLine();
            first = false;
            write(item);
        }
    }

    private void GlobalVariable(GlobalVariable global)
    {
        var sb = new StringBuilder($"{Ref(global)} = ");
        if (global.Initializer == null)
            sb.Append(global.Linkage == Linkage.ExternWeak ? "extern_weak " : "external ");
        else
            sb.Append(LinkagePrefix(global.Linkage));
        if (global.IsThreadLocal)
            sb.Append("thread_local ");
        sb.Append(global.IsConstant ? "constant " : "global ").Append(global.ValueType);
        if (global.Initializer != null)
            sb.Append(' ').Append(Ref(global.Initializer));
        if (global.Section != null)
            sb.Append($", section \"{Escape(global.Section)}\"");
        if (global.Alignment != null)
            sb.Append($", align {global.Alignment}");
        _out.WriteLine(sb);
    }

    private void Function(Function function)
    {
        _locals.Clear();
        bool define = !function.IsDeclaration;
        if (define)
            NameLocals(function);

        var sb = new StringBuilder(define ? "define " : "declare ");
        sb.Append(define || function.Linkage == Linkage.ExternWeak ? LinkagePrefix(function.Linkage) : "");
        sb.Append(CallingConventionPrefix(function.CallingConvention));
        foreach (string attribute in function.ReturnAttributes)
            sb.Append(attribute).Append(' ');
        sb.Append(function.FunctionType.ReturnType).Append(' ').Append(Ref(function)).Append('(');
        var parameters = function.Arguments.Select(a =>
        {
            string attributes = string.Concat(a.Attributes.Select(x => " " + x));
            return define ? $"{a.Type}{attributes} {Ref(a)}" : $"{a.Type}{attributes}";
        });
        if (function.FunctionType.IsVarArg)
            parameters = parameters.Append("...");
        sb.Append(string.Join(", ", parameters)).Append(')');
        foreach (string attribute in function.Attributes)
            sb.Append(' ').Append(attribute);
        if (function.Section != null)
            sb.Append($" section \"{Escape(function.Section)}\"");
        if (function.Alignment != null)
            sb.Append($" align {function.Alignment}");
        if (function.Personality != null)
            sb.Append($" personality ptr {Ref(function.Personality)}");

        if (!define)
        {
            _out.WriteLine(sb);
            return;
        }

        _out.WriteLine(sb.Append(" {"));
        for (int i = 0; i < function.Blocks.Count; i++)
        {
            var block = function.Blocks[i];
            if (i > 0)
                _out.WriteLine();
            _out.WriteLine(Ref(block)[1..] + ":");
            if (block.Terminator == null)
                throw new InvalidOperationException($"block {Ref(block)} of {Ref(function)} doesn't end in a terminator");
            foreach (var instruction in block.Instructions)
                _out.WriteLine("  " + Instruction(instruction));
        }
        _out.WriteLine("}");
    }

    /// <summary>
    /// Spells every argument, block and value-producing instruction of the function. Named ones
    /// get their name, made unique with .1, .2, ...; the rest are numbered in order, as LLVM
    /// requires.
    /// </summary>
    private void NameLocals(Function function)
    {
        var used = new HashSet<string>(StringComparer.Ordinal);
        int next = 0;
        void Name(LocalValue value)
        {
            if (value.Name is not { } name)
            {
                _locals[value] = "%" + next++;
                return;
            }
            string unique = name;
            for (int i = 1; !used.Add(unique); i++)
                unique = $"{name}.{i}";
            _locals[value] = LLVMNames.Format('%', unique);
        }

        foreach (var argument in function.Arguments)
            Name(argument);
        foreach (var block in function.Blocks)
        {
            Name(block);
            foreach (var instruction in block.Instructions)
            {
                if (instruction.Type is not VoidType)
                    Name(instruction);
            }
        }
    }

    private string Instruction(Instruction instruction)
    {
        string result = instruction.Type is VoidType ? "" : Ref(instruction) + " = ";
        return result + instruction switch
        {
            BinaryInstruction b => $"{Keyword(b.Op)}{Flags(b.Flags)} {b.Type} {Ref(b.Left)}, {Ref(b.Right)}",
            ICmpInstruction c => $"icmp {Keyword(c.Predicate)} {Typed(c.Left)}, {Ref(c.Right)}",
            FCmpInstruction c => $"fcmp {Keyword(c.Predicate)} {Typed(c.Left)}, {Ref(c.Right)}",
            CastInstruction c => $"{Keyword(c.Op)} {Typed(c.Operand)} to {c.Type}",
            AllocaInstruction a => $"alloca {a.AllocatedType}{(a.Count != null ? ", " + Typed(a.Count) : "")}{Align(a.Alignment)}",
            LoadInstruction l => $"load {Atomic(l.Ordering)}{(l.IsVolatile ? "volatile " : "")}{l.Type}, {Typed(l.Address)}{Ordering(l.Ordering)}{Align(l.Alignment)}",
            StoreInstruction s => $"store {Atomic(s.Ordering)}{(s.IsVolatile ? "volatile " : "")}{Typed(s.StoredValue)}, {Typed(s.Address)}{Ordering(s.Ordering)}{Align(s.Alignment)}",
            AtomicRMWInstruction a => $"atomicrmw {Keyword(a.Op)} {Typed(a.Address)}, {Typed(a.Operand)} {Keyword(a.Ordering)}{Align(a.Alignment)}",
            CmpXchgInstruction c =>
                $"cmpxchg {Typed(c.Address)}, {Typed(c.Expected)}, {Typed(c.Replacement)} {Keyword(c.SuccessOrdering)} {Keyword(c.FailureOrdering)}{Align(c.Alignment)}",
            FenceInstruction f => $"fence {Keyword(f.Ordering)}",
            GetElementPtrInstruction g =>
                $"getelementptr {(g.InBounds ? "inbounds " : "")}{g.SourceElementType}, {Typed(g.Address)}, {string.Join(", ", g.Indices.Select(Typed))}",
            CallInstruction c => $"call {Call(c)}",
            InvokeInstruction i => $"invoke {Call(i)}\n          to {Typed(i.Normal)} unwind {Typed(i.Unwind)}",
            LandingPadInstruction l => $"landingpad {l.Type}{(l.IsCleanup ? " cleanup" : "")}" +
                string.Concat(l.Catches.Select(c => $"\n          catch {Typed(c)}")),
            ResumeInstruction r => $"resume {Typed(r.ResumedValue)}",
            ExtractValueInstruction e => $"extractvalue {Typed(e.Aggregate)}, {e.Index}",
            InsertValueInstruction i => $"insertvalue {Typed(i.Aggregate)}, {Typed(i.Element)}, {i.Index}",
            SelectInstruction s => $"select {Typed(s.Condition)}, {Typed(s.IfTrue)}, {Typed(s.IfFalse)}",
            PhiInstruction p => $"phi {p.Type} {string.Join(", ", p.Incoming.Select(i => $"[ {Ref(i.Value)}, {Ref(i.Block)} ]"))}",
            ReturnInstruction { ReturnValue: { } value } => $"ret {Typed(value)}",
            ReturnInstruction => "ret void",
            BranchInstruction b => $"br {Typed(b.Target)}",
            CondBranchInstruction b => $"br {Typed(b.Condition)}, {Typed(b.IfTrue)}, {Typed(b.IfFalse)}",
            SwitchInstruction s => $"switch {Typed(s.Operand)}, {Typed(s.DefaultTarget)} [" +
                string.Concat(s.Cases.Select(c => $"\n    {Typed(c.Value)}, {Typed(c.Target)}")) + "\n  ]",
            UnreachableInstruction => "unreachable",
            _ => throw new NotImplementedException($"writing a {instruction.GetType().Name}"),
        };
    }

    /// <summary>What follows call or invoke: the callee and arguments, then call site attributes.</summary>
    private string Call(CallBase call)
    {
        string callee = call.Callee is InlineAsm asm
            ? $"asm {(asm.HasSideEffects ? "sideeffect " : "")}\"{Escape(asm.Asm)}\", \"{Escape(asm.Constraints)}\""
            : Ref(call.Callee);
        // A varargs callee needs its whole function type spelled out; any other just its return type.
        string type = call.FunctionType.IsVarArg ? call.FunctionType.ToString() : call.FunctionType.ReturnType.ToString();
        string attributes = string.Concat(call.Attributes.Select(a => " " + a));
        string returnAttributes = string.Concat(call.ReturnAttributes.Select(a => a + " "));
        var arguments = call.Arguments.Select((argument, i) =>
            $"{argument.Type}{string.Concat(call.ArgumentAttributes[i].Select(a => " " + a))} {Ref(argument)}");
        return $"{CallingConventionPrefix(call.CallingConvention)}{returnAttributes}{type} {callee}({string.Join(", ", arguments)}){attributes}";
    }

    private string Typed(Value value) => $"{value.Type} {Ref(value)}";

    private string Ref(Value value) => value switch
    {
        GlobalValue g => LLVMNames.Format('@', g.Name),
        LocalValue l => _locals.TryGetValue(l, out var name)
            ? name
            : throw new InvalidOperationException($"a {l.GetType().Name} used outside the function that defines it, or never inserted into it"),
        ConstantInt c => c.Type.Equals(LLVMType.I1) ? (c.Value.IsZero ? "false" : "true") : c.Value.ToString(),
        // Hexadecimal is always exact. Floats are spelled as the double with the same value.
        ConstantFloat f => $"0x{BitConverter.DoubleToInt64Bits(((FloatingPointType)f.Type).Bits == 32 ? (float)f.Value : f.Value):X16}",
        ConstantNull => "null",
        ConstantIntToPtr c => $"inttoptr ({Typed(c.Value)} to {c.Type})",
        ConstantByteOffset g => $"getelementptr (i8, {Typed(g.Pointer)}, {Typed(g.Offset)})",
        ConstantZero => "zeroinitializer",
        Undef => "undef",
        Poison => "poison",
        ConstantBytes b => $"c\"{LLVMNames.Escape(b.Bytes.AsSpan())}\"",
        ConstantArray a => $"[{string.Join(", ", a.Elements.Select(Typed))}]",
        ConstantStruct s => StructValue(s),
        _ => throw new NotImplementedException($"writing a {value.GetType().Name} operand"),
    };

    private string StructValue(ConstantStruct value)
    {
        bool packed = value.Type is StructType { Packed: true } or NamedStructType { Packed: true };
        string body = value.Elements.Length == 0 ? "{}" : $"{{ {string.Join(", ", value.Elements.Select(Typed))} }}";
        return packed ? $"<{body}>" : body;
    }

    private static string Escape(string s) => LLVMNames.Escape(Encoding.UTF8.GetBytes(s));

    private static string Align(int? alignment) => alignment is { } a ? $", align {a}" : "";

    private static string Flags(ArithmeticFlags flags) =>
        ((flags & ArithmeticFlags.NoUnsignedWrap) != 0 ? " nuw" : "")
        + ((flags & ArithmeticFlags.NoSignedWrap) != 0 ? " nsw" : "")
        + ((flags & ArithmeticFlags.Exact) != 0 ? " exact" : "");

    private static string Keyword<T>(T value) where T : Enum => value.ToString().ToLowerInvariant();

    private static string Keyword(AtomicOrdering ordering) => ordering switch
    {
        AtomicOrdering.Monotonic => "monotonic",
        AtomicOrdering.Acquire => "acquire",
        AtomicOrdering.Release => "release",
        AtomicOrdering.AcquireRelease => "acq_rel",
        AtomicOrdering.SequentiallyConsistent => "seq_cst",
        _ => throw new ArgumentOutOfRangeException(nameof(ordering)),
    };

    /// <summary>What an atomic load or store has after load or store.</summary>
    private static string Atomic(AtomicOrdering? ordering) => ordering != null ? "atomic " : "";

    /// <summary>What an atomic load or store has after its address.</summary>
    private static string Ordering(AtomicOrdering? ordering) => ordering is { } o ? " " + Keyword(o) : "";

    private static string LinkagePrefix(Linkage linkage) => linkage switch
    {
        Linkage.External => "",
        Linkage.Internal => "internal ",
        Linkage.Private => "private ",
        Linkage.LinkOnceOdr => "linkonce_odr ",
        Linkage.WeakOdr => "weak_odr ",
        Linkage.ExternWeak => "extern_weak ",
        _ => throw new ArgumentOutOfRangeException(nameof(linkage)),
    };

    private static string CallingConventionPrefix(CallingConvention convention) => convention switch
    {
        CallingConvention.C => "",
        CallingConvention.Fast => "fastcc ",
        CallingConvention.Cold => "coldcc ",
        _ => throw new ArgumentOutOfRangeException(nameof(convention)),
    };
}
