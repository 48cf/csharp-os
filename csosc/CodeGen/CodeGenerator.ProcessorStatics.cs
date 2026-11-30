using System.Collections.Immutable;
using Csosc.LLVM;

namespace Csosc.CodeGen;

internal sealed partial class CodeGenerator
{
    /// <summary>The symbol of the first processor's block of processor statics: what its register points at first.</summary>
    public const string BootBlockSymbol = "csosc_processor_statics";

    private ProcessorStaticLayout? _processorStatics;
    private GlobalVariable? _bootBlock;
    private GlobalVariable? _processorStaticReferences;

    /// <summary>Where each processor static is in a processor's block.</summary>
    public ProcessorStaticLayout ProcessorStatics =>
        _processorStatics ?? throw new InvalidOperationException("the processor statics aren't laid out yet");

    /// <summary>
    /// The first processor's block: exported (start-up code can point the register at it), and
    /// already holding its own address in its first word; zero but for that.
    /// </summary>
    public GlobalVariable BootBlock
    {
        get
        {
            if (_bootBlock != null)
                return _bootBlock;
            int size = ProcessorStatics.Size;
            var type = new StructType([LLVMType.Ptr, new ArrayType(LLVMType.I8, size - Types.PointerSize)]);
            _bootBlock = Module.AddGlobalVariable(BootBlockSymbol, type);
            _bootBlock.Linkage = Linkage.External;
            _bootBlock.Alignment = 16;
            _bootBlock.Initializer = new ConstantStruct(type, [_bootBlock, new ConstantZero(type.Elements[1])]);
            return _bootBlock;
        }
    }

    /// <summary>The offsets of the processor statics that hold references, the count first: what the collector scans each block for.</summary>
    public GlobalVariable ProcessorStaticReferences
    {
        get
        {
            if (_processorStaticReferences != null)
                return _processorStaticReferences;
            var offsets = new List<int>();
            foreach (var (processorStatic, offset) in ProcessorStatics.Offsets)
                Types.AddReferenceOffsets(processorStatic.FieldType, offset, offsets);
            offsets.Sort();
            var elements = offsets.Prepend(offsets.Count).Select(o => (Constant)ConstantInt.Get(LLVMType.I32, o)).ToImmutableArray();
            _processorStaticReferences = Module.AddGlobalVariable("<processor static references>", new ArrayType(LLVMType.I32, elements.Length));
            _processorStaticReferences.Linkage = Linkage.Internal;
            _processorStaticReferences.IsConstant = true;
            _processorStaticReferences.Alignment = 4;
            _processorStaticReferences.Initializer = new ConstantArray(LLVMType.I32, elements);
            return _processorStaticReferences;
        }
    }

    /// <summary>
    /// The LLVM target features every function is compiled with, with the method's own (from
    /// [TargetFeatures]) after them, or null for none. On AArch64, x18 is reserved: it points at
    /// the processor's block of processor statics, so compiled code mustn't use it for anything else.
    /// </summary>
    private string? TargetFeatures(string? methodFeatures)
    {
        string? always = Target.Architecture == Architecture.AArch64 ? "+reserve-x18" : null;
        return (always, methodFeatures) switch
        {
            (null, var features) => features,
            (var features, null) => features,
            var (first, second) => $"{first},{second}",
        };
    }
}
