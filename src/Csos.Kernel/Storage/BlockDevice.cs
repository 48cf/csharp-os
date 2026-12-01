using System;
using System.Threading.Tasks;
using Csos.Kernel.Devices;
using Csos.Kernel.Memory;

namespace Csos.Kernel.Storage;

/// <summary>
/// Storage read and written in whole blocks: a disk, or a partition of one. It's a node of the
/// device tree, under the device that provides it (a disk under its controller, a partition
/// under its disk), so drivers can bind to it as they do to hardware. Its driver adds it with
/// <see cref="BlockDevices.AddAsync"/>, which names it and finds its partitions.
/// </summary>
/// <remarks>
/// ReadAsync and WriteAsync check what they're asked (whole blocks, on the device, not written
/// if it's read-only), so a subclass's ReadBlocksAsync and WriteBlocksAsync only do the I/O.
/// </remarks>
internal abstract class BlockDevice : Device
{
    private string _name = "";

    /// <summary>Its name, which BlockDevices gives it, unique among every block device's: "disk0", "disk0p1".</summary>
    public override string Name => _name;

    /// <summary>The bytes in a block: a power of 2, at least 512.</summary>
    public abstract int BlockSize { get; }

    /// <summary>How many blocks it has.</summary>
    public abstract ulong BlockCount { get; }

    public virtual bool ReadOnly => false;

    /// <summary>How many bytes it has.</summary>
    public ulong Size => BlockCount * (ulong)BlockSize;

    public override string Description => $"{BlockCount} blocks of {BlockSize} bytes ({FormatSize(Size)}){(ReadOnly ? ", read-only" : "")}";

    /// <summary>
    /// Fills the memory the list describes (whole blocks) from the first block on: the device
    /// writes into it directly, so nothing else may touch it until this completes.
    /// </summary>
    public Task ReadAsync(ulong firstBlock, ScatterGatherList buffer)
    {
        CheckRange(firstBlock, buffer);
        return buffer.Length == 0 ? Task.CompletedTask : ReadBlocksAsync(firstBlock, buffer);
    }

    /// <summary>
    /// Writes the memory the list describes (whole blocks) from the first block on: the device
    /// reads it directly, so nothing may change it until this completes.
    /// </summary>
    public Task WriteAsync(ulong firstBlock, ScatterGatherList buffer)
    {
        if (ReadOnly)
            throw new InvalidOperationException($"{Name} is read-only");
        CheckRange(firstBlock, buffer);
        return buffer.Length == 0 ? Task.CompletedTask : WriteBlocksAsync(firstBlock, buffer);
    }

    /// <summary>Has what's been written reach the storage, past any cache in front of it.</summary>
    public virtual Task FlushAsync() => Task.CompletedTask;

    /// <summary>Fills what the list describes, which is whole blocks (at least one), all of them on the device.</summary>
    protected abstract Task ReadBlocksAsync(ulong firstBlock, ScatterGatherList buffer);

    /// <summary>Writes what the list describes, which is whole blocks (at least one), all of them on the device; it's never called if the device is read-only.</summary>
    protected abstract Task WriteBlocksAsync(ulong firstBlock, ScatterGatherList buffer);

    internal void SetName(string name) => _name = name;

    protected internal override void OnRemoved() => BlockDevices.Remove(this);

    private void CheckRange(ulong firstBlock, ScatterGatherList buffer)
    {
        if (buffer == null)
            throw new ArgumentNullException(nameof(buffer));
        if (buffer.Length % (ulong)BlockSize != 0)
            throw new ArgumentException($"{buffer.Length} bytes aren't whole {BlockSize}-byte blocks", nameof(buffer));
        ulong count = buffer.Length / (ulong)BlockSize;
        if (firstBlock > BlockCount || count > BlockCount - firstBlock)
            throw new ArgumentOutOfRangeException(nameof(firstBlock), $"blocks {firstBlock}+{count} of {Name}'s {BlockCount}");
    }

    /// <summary>A size for people, in the largest unit it's a whole number of: "1 MiB", "1536 KiB", "700 bytes".</summary>
    internal static string FormatSize(ulong bytes)
    {
        string[] units = ["bytes", "KiB", "MiB", "GiB", "TiB"];
        int unit = 0;
        while (unit < units.Length - 1 && bytes >= 1024 && bytes % 1024 == 0)
        {
            bytes /= 1024;
            unit++;
        }
        return $"{bytes} {units[unit]}";
    }
}
