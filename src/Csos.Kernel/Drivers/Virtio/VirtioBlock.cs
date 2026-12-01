using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Csos.Kernel.Devices;
using Csos.Kernel.Memory;
using Csos.Kernel.Storage;
using Csos.Kernel.Tasks;

namespace Csos.Kernel.Drivers.Virtio;

/// <summary>
/// A virtio block device (virtio-blk): a disk, which requests address in 512-byte sectors
/// whatever its block size. Each request is a chain: a header the device reads (the operation
/// and the first sector), the data (read by the device for a write, written for a read), and a
/// status byte it writes. The data is the caller's memory, a descriptor per segment of its
/// scatter-gather list: as many segments a request as the device takes (SEG_MAX), none longer
/// than it takes (SIZE_MAX), and the requests a transfer needs all go at once.
/// </summary>
internal sealed class VirtioBlockDevice : BlockDevice, IDisposable
{
    private const int SectorSize = 512;

    /// <summary>The most bytes a request moves (and the biggest block size taken).</summary>
    private const int MaxTransfer = 1024 * 1024;

    // Request types, and status values.
    private const uint RequestIn = 0, RequestOut = 1, RequestFlush = 4;
    private const byte StatusOk = 0, StatusIoError = 1, StatusUnsupported = 2;

    // Each request's header (16 bytes) and status byte, in a slot of its own of a buffer.
    private const int SlotSize = 32;

    private readonly ulong _sectorsPerBlock;
    private readonly int _maxSegments;
    private readonly ulong _maxSegmentLength;
    private readonly DmaBuffer _slots;
    private readonly AsyncQueue<int> _freeSlots;

    public VirtioBlockDevice(VirtioDevice device)
    {
        VirtioDevice = device;
        var transport = device.Transport;
        // Configuration: capacity in sectors (64 bits at 0); with SIZE_MAX and SEG_MAX, the most
        // bytes a segment has and segments a request has (32 bits each, at 8 and 12); with
        // BLK_SIZE, the block size (32 bits at 20): if it's not a power of 2 from 512 to the most
        // a request moves, sectors.
        ulong sectors = transport.ReadDeviceConfiguration(() => transport.DeviceRead64(0));
        uint blockSize = device.HasFeature(VirtioBlockDriver.FeatureBlockSize) ? transport.DeviceRead32(20) : SectorSize;
        if (blockSize < SectorSize || blockSize > MaxTransfer || (blockSize & (blockSize - 1)) != 0)
            blockSize = SectorSize;
        BlockSize = (int)blockSize;
        _sectorsPerBlock = blockSize / SectorSize;
        BlockCount = sectors / _sectorsPerBlock;
        ReadOnly = device.HasFeature(VirtioBlockDriver.FeatureReadOnly);

        var queue = device.Queues[0];
        // The header and the status take two of the chain's buffers.
        int segments = queue.MaxChain - 2;
        if (device.HasFeature(VirtioBlockDriver.FeatureSegmentMax) && transport.DeviceRead32(12) is var segmentMax and > 0 && segmentMax < segments)
            segments = (int)segmentMax;
        _maxSegments = segments;
        _maxSegmentLength = device.HasFeature(VirtioBlockDriver.FeatureSizeMax) && transport.DeviceRead32(8) is var sizeMax and >= SectorSize ? sizeMax : uint.MaxValue;
        _slots = new DmaBuffer((ulong)(queue.Size * SlotSize));
        _freeSlots = new AsyncQueue<int>(queue.Size);
        for (int i = 0; i < queue.Size; i++)
            _freeSlots.TryAdd(i);
    }

    public VirtioDevice VirtioDevice { get; }
    public override int BlockSize { get; }
    public override ulong BlockCount { get; }
    public override bool ReadOnly { get; }

    public override string Description => "virtio disk, " + base.Description;

    /// <summary>Frees the requests' headers: only once the device has been reset, so it no longer uses them.</summary>
    public void Dispose() => _slots.Dispose();

    protected override Task ReadBlocksAsync(ulong firstBlock, ScatterGatherList buffer) => TransferAsync(RequestIn, firstBlock, buffer);

    protected override Task WriteBlocksAsync(ulong firstBlock, ScatterGatherList buffer) => TransferAsync(RequestOut, firstBlock, buffer);

    /// <summary>Has what's been written reach the disk (if the device caches writes and says it can flush).</summary>
    public override Task FlushAsync() =>
        VirtioDevice.HasFeature(VirtioBlockDriver.FeatureFlush) ? RequestAsync(RequestFlush, 0, null) : Task.CompletedTask;

    /// <summary>
    /// Moves what the list describes as requests of whole blocks, each as much as the device
    /// takes at once, all of them submitted before any is awaited. Fails (once they've all
    /// finished, so the device is done with the memory) if any did.
    /// </summary>
    private async Task TransferAsync(uint type, ulong firstBlock, ScatterGatherList buffer)
    {
        var requests = new List<Task>();
        for (ulong done = 0; done < buffer.Length;)
        {
            ulong length = RequestLength(buffer.Slice(done, buffer.Length - done));
            requests.Add(RequestAsync(type, firstBlock * _sectorsPerBlock + done / SectorSize, buffer.Slice(done, length)));
            done += length;
        }
        await Task.WhenAll(requests.ToArray());
    }

    /// <summary>How much of what's left the next request moves: whole blocks, in at most as many segments as the device takes.</summary>
    private ulong RequestLength(ScatterGatherList rest)
    {
        var segments = rest.Split(_maxSegmentLength);
        ulong length = 0;
        for (int i = 0; i < segments.Length && i < _maxSegments; i++)
            length += segments[i].Length;
        if (length > MaxTransfer)
            length = MaxTransfer;
        length -= length % (ulong)BlockSize;
        if (length == 0)
            throw new InvalidOperationException($"a block's memory is in more than the {_maxSegments} segments a request takes");
        return length;
    }

    private async Task RequestAsync(uint type, ulong sector, ScatterGatherList data)
    {
        int slot = await _freeSlots.TakeAsync();
        try
        {
            ulong header = (ulong)(slot * SlotSize);
            var bytes = _slots.AsSpan(header, SlotSize);
            bytes.Clear();
            WriteUInt32(bytes, 0, type);
            WriteUInt64(bytes, 8, sector);
            var chain = new List<VirtqueueBuffer> { new VirtqueueBuffer(_slots.Physical + header, 16, deviceWritable: false) };
            if (data != null)
            {
                foreach (var segment in data.Split(_maxSegmentLength))
                    chain.Add(new VirtqueueBuffer(segment.Physical, (uint)segment.Length, deviceWritable: type == RequestIn));
            }
            chain.Add(new VirtqueueBuffer(_slots.Physical + header + 16, 1, deviceWritable: true));
            await VirtioDevice.Queues[0].SubmitAsync(chain.ToArray());
            byte status = _slots.ReadByte(header + 16);
            if (status != StatusOk)
                throw new InvalidOperationException(status switch
                {
                    StatusIoError => $"I/O error at sector {sector}",
                    StatusUnsupported => $"request type {type} isn't supported",
                    _ => $"request failed with status {status}",
                });
        }
        finally
        {
            _freeSlots.TryAdd(slot);
        }
    }

    private static void WriteUInt32(Span<byte> bytes, int offset, uint value)
    {
        for (int i = 0; i < 4; i++)
            bytes[offset + i] = (byte)(value >> (8 * i));
    }

    private static void WriteUInt64(Span<byte> bytes, int offset, ulong value)
    {
        WriteUInt32(bytes, offset, (uint)value);
        WriteUInt32(bytes, offset + 4, (uint)(value >> 32));
    }
}

/// <summary>Drives virtio disks: each is a block device, under the virtio device in the device tree.</summary>
[Driver]
internal sealed class VirtioBlockDriver : VirtioDriver
{
    public const ulong FeatureSizeMax = 1UL << 1, FeatureSegmentMax = 1UL << 2;
    public const ulong FeatureReadOnly = 1UL << 5, FeatureBlockSize = 1UL << 6, FeatureFlush = 1UL << 9;

    public override string Name => "virtio-blk";
    public override DeviceMatch[] Matches { get; } = [new VirtioMatch(VirtioDeviceType.Block)];
    protected override ulong WantedFeatures => FeatureSizeMax | FeatureSegmentMax | FeatureReadOnly | FeatureBlockSize | FeatureFlush;
    protected override int QueueCount => 1;

    protected override Task StartAsync(VirtioDevice device)
    {
        var disk = new VirtioBlockDevice(device);
        Log.WriteLine($"csos: virtio-blk: {device.Transport.Device.Path} ({device.Transport.InterruptDescription})");
        return BlockDevices.AddAsync(device.Transport.Device, disk);
    }
}
