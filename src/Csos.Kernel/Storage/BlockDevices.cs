using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Csos.Kernel.Devices;

namespace Csos.Kernel.Storage;

/// <summary>
/// The block devices: the disks drivers add, and the partitions found on them, each in the device
/// tree. Only the event loop touches them.
/// </summary>
internal static class BlockDevices
{
    private static readonly List<BlockDevice> s_all = new();
    private static int s_disks;

    /// <summary>Every block device, disks and partitions, in the order they were added.</summary>
    public static IReadOnlyList<BlockDevice> All => s_all;

    /// <summary>
    /// Names the disk ("disk0"), adds it to the device tree under the device that provides it
    /// (its controller), and then its partitions under it, if it has a partition table. A table
    /// that can't be read is reported, not thrown: the disk is still there.
    /// </summary>
    public static async Task AddAsync(Device parent, BlockDevice disk)
    {
        disk.SetName($"disk{s_disks++}");
        Add(parent, disk);
        try
        {
            await PartitionTables.ScanAsync(disk);
        }
        catch (Exception e)
        {
            Log.WriteLine($"csos: {disk.Name}: couldn't read its partition table: {e.Message}");
        }
    }

    /// <summary>Names the partition after its disk and number ("disk0p1"), and adds it to the device tree under its disk.</summary>
    internal static void AddPartition(Partition partition)
    {
        partition.SetName($"{partition.Disk.Name}p{partition.Number}");
        Add(partition.Disk, partition);
    }

    /// <summary>The device is gone (it's left the device tree).</summary>
    internal static void Remove(BlockDevice device)
    {
        if (s_all.Remove(device))
            Log.WriteLine($"csos: {device.Name}: removed");
    }

    private static void Add(Device parent, BlockDevice device)
    {
        s_all.Add(device);
        DeviceTree.Add(parent, device);
        Log.WriteLine($"csos: {device.Name}: {device.Description}");
    }
}
