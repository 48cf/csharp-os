namespace Csosc.LLVM;

/// <summary>One LLVM module: its target, named struct types, global variables and functions.</summary>
internal sealed class Module
{
    private readonly Dictionary<string, GlobalValue> _globals = new(StringComparer.Ordinal);
    private readonly List<GlobalValue> _globalOrder = [];
    private readonly Dictionary<string, NamedStructType> _namedStructs = new(StringComparer.Ordinal);

    public string? SourceFileName { get; set; }
    /// <summary>The target's data layout string: type sizes and alignments, pointer width, endianness.</summary>
    public string? DataLayout { get; set; }
    public string? TargetTriple { get; set; }

    public IEnumerable<NamedStructType> NamedStructs => _namedStructs.Values;
    public IEnumerable<GlobalVariable> GlobalVariables => _globalOrder.OfType<GlobalVariable>();
    public IEnumerable<Function> Functions => _globalOrder.OfType<Function>();

    public Function AddFunction(string name, FunctionType type) => Add(new Function(this, name, type));

    public GlobalVariable AddGlobalVariable(string name, LLVMType valueType) => Add(new GlobalVariable(this, name, valueType));

    public GlobalValue? GetGlobal(string name) => _globals.GetValueOrDefault(name);

    public NamedStructType AddNamedStruct(string name)
    {
        var type = new NamedStructType(name);
        if (!_namedStructs.TryAdd(name, type))
            throw new InvalidOperationException($"the module already has a type {type}");
        return type;
    }

    private T Add<T>(T global) where T : GlobalValue
    {
        if (!_globals.TryAdd(global.Name, global))
            throw new InvalidOperationException($"the module already has a global {LLVMNames.Format('@', global.Name)}");
        _globalOrder.Add(global);
        return global;
    }
}
