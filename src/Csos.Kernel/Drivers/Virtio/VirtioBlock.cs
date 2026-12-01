using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Csos.Kernel.Memory;
using Csos.Kernel.Storage;

namespace Csos.Kernel.Drivers.Virtio;

/// <summary>
/// A virtio block device (virtio-blk): a disk, which requests address in 512-byte sectors
/// whatever its block size. Each request is a chain: a header the device reads (the operation
/// and the first sector), the data (read by the device for a write, written for a read), and a
/// status byte it writes. Big transfers go as several requests, through one DMA buffer.
/// </summary>
internal sealed class VirtioBlockDevice : BlockDevice
{
    private const int SectorSize = 512;

    /// <summary>The most bytes a request moves.</summary>
    private const int MaxTransfer = 64 * 1024;

    // Request types, and status values.
    private const uint RequestIn = 0, RequestOut = 1, RequestFlush = 4;
    private const byte StatusOk = 0, StatusIoError = 1, StatusUnsupported = 2;

    private readonly ulong _sectorsPerBlock;

    public VirtioBlockDevice(VirtioDevice device)
    {
        VirtioDevice = device;
        var transport = device.Transport;
        // Configuration: capacity in sectors (64 bits at 0), the block size (32 bits at 20, with
        // BLK_SIZE): if it's not a power of 2 from 512 to the most a request moves, sectors.
        ulong sectors = transport.ReadDeviceConfiguration(() => transport.DeviceRead64(0));
        uint blockSize = device.HasFeature(VirtioBlockDriver.FeatureBlockSize) ? transport.DeviceRead32(20) : SectorSize;
        if (blockSize < SectorSize || blockSize > MaxTransfer || (blockSize & (blockSize - 1)) != 0)
            blockSize = SectorSize;
        BlockSize = (int)blockSize;
        _sectorsPerBlock = blockSize / SectorSize;
        BlockCount = sectors / _sectorsPerBlock;
        ReadOnly = device.HasFeature(VirtioBlockDriver.FeatureReadOnly);
    }

    public VirtioDevice VirtioDevice { get; }
    public override int BlockSize { get; }
    public override ulong BlockCount { get; }
    public override bool ReadOnly { get; }

    public override string Description => "virtio disk, " + base.Description;

    protected override async Task ReadBlocksAsync(ulong firstBlock, ScatterGatherList buffer)
    {
        int total = (int)buffer.Length;
        using var data = new DmaBuffer((ulong)(total < MaxTransfer ? total : MaxTransfer));
        for (int done = 0; done < total; done += MaxTransfer)
        {
            int length = total - done < MaxTransfer ? total - done : MaxTransfer;
            await RequestAsync(RequestIn, SectorOf(firstBlock, done), data, (uint)length, deviceWrites: true);
            buffer.CopyFrom((ulong)done, data.AsSpan(0, length));
        }
    }

    protected override async Task WriteBlocksAsync(ulong firstBlock, ScatterGatherList buffer)
    {
        int total = (int)buffer.Length;
        using var data = new DmaBuffer((ulong)(total < MaxTransfer ? total : MaxTransfer));
        for (int done = 0; done < total; done += MaxTransfer)
        {
            int length = total - done < MaxTransfer ? total - done : MaxTransfer;
            buffer.CopyTo((ulong)done, data.AsSpan(0, length));
            await RequestAsync(RequestOut, SectorOf(firstBlock, done), data, (uint)length, deviceWrites: false);
        }
    }

    /// <summary>Has what's been written reach the disk (if the device caches writes and says it can flush).</summary>
    public override Task FlushAsync() =>
        VirtioDevice.HasFeature(VirtioBlockDriver.FeatureFlush) ? RequestAsync(RequestFlush, 0, null, 0, deviceWrites: false) : Task.CompletedTask;

    /// <summary>The sector the bytes from the block on start at (a multiple of the block size: so are the transfers).</summary>
    private ulong SectorOf(ulong block, int bytes) => block * _sectorsPerBlock + (ulong)(bytes / SectorSize);

    private async Task RequestAsync(uint type, ulong sector, DmaBuffer data, uint length, bool deviceWrites)
    {
        // The header (type, reserved, sector) and, after it, the status byte, in one buffer.
        using var header = new DmaBuffer(17);
        header.WriteUInt32(0, type);
        header.WriteUInt64(8, sector);
        var chain = new List<VirtqueueBuffer> { new VirtqueueBuffer(header.Physical, 16, deviceWritable: false) };
        if (data != null)
            chain.Add(new VirtqueueBuffer(data.Physical, length, deviceWrites));
        chain.Add(new VirtqueueBuffer(header.Physical + 16, 1, deviceWritable: true));
        await VirtioDevice.Queues[0].SubmitAsync(chain.ToArray());
        byte status = header.ReadByte(16);
        if (status != StatusOk)
            throw new InvalidOperationException(status switch
            {
                StatusIoError => $"I/O error at sector {sector}",
                StatusUnsupported => $"request type {type} isn't supported",
                _ => $"request failed with status {status}",
            });
    }
}

/// <summary>Drives virtio disks: each is a block device, under the virtio device in the device tree.</summary>
internal sealed class VirtioBlockDriver : VirtioDriver
{
    public const ulong FeatureReadOnly = 1UL << 5, FeatureBlockSize = 1UL << 6, FeatureFlush = 1UL << 9;

    public override string Name => "virtio-blk";
    protected override VirtioDeviceType DeviceType => VirtioDeviceType.Block;
    protected override ulong WantedFeatures => FeatureReadOnly | FeatureBlockSize | FeatureFlush;
    protected override int QueueCount => 1;

    protected override Task StartAsync(VirtioDevice device)
    {
        var disk = new VirtioBlockDevice(device);
        Log.WriteLine($"csos: virtio-blk: {device.Transport.Device.Path} ({device.Transport.InterruptDescription})");
        return BlockDevices.AddAsync(device.Transport.Device, disk);
    }
}
