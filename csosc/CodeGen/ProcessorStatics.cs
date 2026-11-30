using Csosc.LLVM;
using FieldDesc = Csosc.TypeSystem.FieldDesc;

namespace Csosc.CodeGen;

/// <summary>
/// The block of processor statics ([Csos.Hardware.ProcessorStatic] fields): where each field is
/// in it. Its first word is the block's own address; the fields follow, each aligned to its size,
/// and the block is a multiple of 16 bytes.
/// </summary>
/// <remarks>
/// Each access to a field is one instruction relative to the register that points at the block,
/// so its offset must fit in that instruction: RISC-V's loads and stores take 12-bit signed
/// offsets, so the block is 2 KiB at most (the others reach further).
/// </remarks>
internal sealed class ProcessorStaticLayout
{
    /// <summary>The biggest a block can be, so each field's offset fits in one load or store on every architecture.</summary>
    public const int MaxSize = 2048;

    /// <summary>Where the block's own address is.</summary>
    public const int SelfOffset = 0;

    private readonly Dictionary<FieldDesc, int> _offsets;

    private ProcessorStaticLayout(Dictionary<FieldDesc, int> offsets, int size)
    {
        _offsets = offsets;
        Size = size;
    }

    /// <summary>How big the block is, in bytes.</summary>
    public int Size { get; }

    /// <summary>The fields, and where each is in the block.</summary>
    public IReadOnlyDictionary<FieldDesc, int> Offsets => _offsets;

    public int OffsetOf(FieldDesc field) =>
        _offsets.TryGetValue(field, out int offset)
            ? offset
            : throw new InvalidOperationException($"{field} is used, but the reachability scan didn't find it");

    /// <summary>Lays out the fields (those of them that are processor statics), checking each can be one.</summary>
    public static ProcessorStaticLayout Compute(IEnumerable<FieldDesc> fields, TypeLowering types)
    {
        var offsets = new Dictionary<FieldDesc, int>();
        int size = types.PointerSize;
        // In a stable order (biggest first, so there's little padding), not the scan's.
        var processorStatics = fields.Where(f => f.IsProcessorStatic).Distinct()
            .Select(f => (Field: f, Size: SizeOf(f, types)))
            .OrderByDescending(f => f.Size).ThenBy(f => f.Field.ToString(), StringComparer.Ordinal);
        foreach (var (field, fieldSize) in processorStatics)
        {
            size = (size + fieldSize - 1) / fieldSize * fieldSize;
            offsets[field] = size;
            size += fieldSize;
        }
        size = (size + 15) / 16 * 16;
        if (size > MaxSize)
            throw new CompilationException(
                $"the processor statics take {size} bytes, more than the {MaxSize} one instruction can reach on every architecture: " +
                "put what's big in an object one of them refers to");
        return new ProcessorStaticLayout(offsets, size);
    }

    /// <summary>The field's size, after checking it can be a processor static: a static field of a type read and written in one instruction.</summary>
    private static int SizeOf(FieldDesc field, TypeLowering types)
    {
        if (!field.IsStatic)
            throw new CompilationException($"{field} is [ProcessorStatic], but it isn't static");
        if (!IsSingleInstruction(types.Storage(field.FieldType)) || types.IsStruct(field.FieldType))
            throw new CompilationException(
                $"{field} is [ProcessorStatic], but its type, {field.FieldType}, can't be read or written in one instruction: " +
                "make it an integer, bool, char, enum, float, double, reference or pointer (an object can hold the rest)");
        return types.SizeOf(field.FieldType);
    }

    /// <summary>Whether values of the LLVM type are loaded and stored in one instruction: integers of at most 64 bits, pointers, floats and doubles.</summary>
    public static bool IsSingleInstruction(LLVMType type) => type switch
    {
        IntegerType integer => integer.Bits is 8 or 16 or 32 or 64,
        PointerType => true,
        FloatingPointType floating => floating.Bits is 32 or 64,
        _ => false,
    };
}
