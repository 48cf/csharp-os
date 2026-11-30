using System.Collections.Immutable;

namespace Csosc.LLVM;

internal enum Linkage
{
    /// <summary>Visible to other object files (the default; no keyword).</summary>
    External,
    /// <summary>Local to this module, like C's static.</summary>
    Internal,
    /// <summary>Like Internal, and not even in the object file's symbol table.</summary>
    Private,
    /// <summary>One copy is kept when several modules define it; dropped when unused.</summary>
    LinkOnceOdr,
    /// <summary>One copy is kept when several modules define it.</summary>
    WeakOdr,
    /// <summary>A declaration that is null when nothing defines it.</summary>
    ExternWeak,
}

internal enum CallingConvention
{
    C,
    Fast,
    Cold,
}

/// <summary>A function or global variable. Its value, as an operand, is its address: a ptr.</summary>
internal abstract class GlobalValue(Module module, string name) : Constant(LLVMType.Ptr)
{
    public Module Module { get; } = module;
    public string Name { get; } = name;
    public Linkage Linkage { get; set; }
    public string? Section { get; set; }
    public int? Alignment { get; set; }
}

internal sealed class GlobalVariable(Module module, string name, LLVMType valueType) : GlobalValue(module, name)
{
    public LLVMType ValueType { get; } = valueType;

    /// <summary>Null makes this a declaration of a variable defined elsewhere.</summary>
    public Constant? Initializer
    {
        get;
        set => field = value == null || value.Type.Equals(ValueType)
            ? value
            : throw new ArgumentException($"a {value.Type} initializer for a {ValueType} global {Name}");
    }

    /// <summary>Never written: LLVM may put it in read-only memory and fold loads from it.</summary>
    public bool IsConstant { get; set; }
    public bool IsThreadLocal { get; set; }
}

internal sealed class Function : GlobalValue
{
    private readonly List<BasicBlock> _blocks = [];

    public Function(Module module, string name, FunctionType functionType) : base(module, name)
    {
        FunctionType = functionType;
        Arguments = [.. functionType.ParameterTypes.Select((t, i) => new Argument(this, i, t))];
    }

    public FunctionType FunctionType { get; }
    public ImmutableArray<Argument> Arguments { get; }
    public IReadOnlyList<BasicBlock> Blocks => _blocks;
    /// <summary>A function without blocks is a declaration of one defined elsewhere.</summary>
    public bool IsDeclaration => _blocks.Count == 0;
    public CallingConvention CallingConvention { get; set; }
    /// <summary>Function attributes, in IR spelling: nounwind, noreturn, noinline, ...</summary>
    public List<string> Attributes { get; } = [];
    /// <summary>Return value attributes: noalias, zeroext, ...</summary>
    public List<string> ReturnAttributes { get; } = [];
    /// <summary>The function the unwinder asks, for each frame of this function, what its landing pads do with an exception.</summary>
    public Function? Personality { get; set; }

    public BasicBlock AppendBlock(string? name = null)
    {
        var block = new BasicBlock(this) { Name = name };
        _blocks.Add(block);
        return block;
    }
}

/// <summary>A straight run of instructions ending in one terminator (ret, br, switch, invoke, resume, unreachable).</summary>
internal sealed class BasicBlock : LocalValue
{
    private readonly List<Instruction> _instructions = [];

    internal BasicBlock(Function parent) : base(LLVMType.Label) => Parent = parent;

    public Function Parent { get; }
    public IReadOnlyList<Instruction> Instructions => _instructions;
    public Instruction? Terminator => _instructions.Count > 0 && _instructions[^1].IsTerminator ? _instructions[^1] : null;

    public void Append(Instruction instruction)
    {
        if (Terminator != null)
            throw new InvalidOperationException($"appending {instruction.GetType().Name} after the block's terminator");
        if (instruction.Parent != null)
            throw new InvalidOperationException("the instruction is already in a block");
        instruction.Parent = this;
        _instructions.Add(instruction);
    }
}
