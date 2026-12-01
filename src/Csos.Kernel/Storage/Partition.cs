using System.Threading.Tasks;
using Csos.Kernel.Memory;

namespace Csos.Kernel.Storage;

/// <summary>The partition tables that describe partitions.</summary>
internal enum PartitionScheme
{
    Mbr,
    Gpt,
}

/// <summary>
/// A partition: some of a disk's blocks, from the first, which a partition table on the disk
/// describes. It's a block device of its own, under its disk in the device tree; its block 0 is
/// the disk's FirstBlock.
/// </summary>
internal sealed class Partition(BlockDevice disk, int number, ulong firstBlock, ulong blockCount, PartitionScheme scheme, string type, string label) : BlockDevice
{
    public BlockDevice Disk { get; } = disk;

    /// <summary>Its number in the table: from 1 (an MBR's logical partitions, in its extended one, from 5).</summary>
    public int Number { get; } = number;

    /// <summary>Where it starts on the disk, in the disk's blocks.</summary>
    public ulong FirstBlock { get; } = firstBlock;

    public PartitionScheme Scheme { get; } = scheme;

    /// <summary>What the table says it's for: an MBR's type byte ("0x83"), a GPT's type GUID; followed by what that's known to mean.</summary>
    public string Type { get; } = type;

    /// <summary>A GPT partition's name; "" for an MBR's.</summary>
    public string Label { get; } = label;

    public override int BlockSize => Disk.BlockSize;
    public override ulong BlockCount { get; } = blockCount;
    public override bool ReadOnly => Disk.ReadOnly;

    public override string Description =>
        $"{(Scheme == PartitionScheme.Gpt ? "GPT" : "MBR")} partition {Number}, {Type}{(Label.Length > 0 ? $", \"{Label}\"" : "")}: {FormatSize(Size)} from block {FirstBlock}";

    public override Task FlushAsync() => Disk.FlushAsync();

    protected override Task ReadBlocksAsync(ulong firstBlock, ScatterGatherList buffer) => Disk.ReadAsync(FirstBlock + firstBlock, buffer);

    protected override Task WriteBlocksAsync(ulong firstBlock, ScatterGatherList buffer) => Disk.WriteAsync(FirstBlock + firstBlock, buffer);
}
