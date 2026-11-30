using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Csos.Kernel.Drivers;
using Csos.Kernel.Memory;

namespace Csos.Kernel.Virtio;

/// <summary>
/// A virtio block device (virtio-blk): a disk of 512-byte sectors. Each request is a chain: a
/// header the device reads (the operation and the first sector), the data (read by the device
/// for a write, written for a read), and a status byte it writes.
/// </summary>
internal sealed class VirtioBlockDevice
{
    public const int SectorSize = 512;

    // Request types, and status values.
    private const uint RequestIn = 0, RequestOut = 1, RequestFlush = 4;
    private const byte StatusOk = 0, StatusIoError = 1, StatusUnsupported = 2;

    public VirtioBlockDevice(VirtioDevice device)
    {
        Device = device;
        var transport = device.Transport;
        // Configuration: capacity in sectors (64 bits at 0), the block size (32 bits at 20, with BLK_SIZE).
        Capacity = transport.ReadDeviceConfiguration(() => transport.DeviceRead64(0));
        BlockSize = device.HasFeature(VirtioBlockDriver.FeatureBlockSize) ? transport.DeviceRead32(20) : SectorSize;
        ReadOnly = device.HasFeature(VirtioBlockDriver.FeatureReadOnly);
    }

    public VirtioDevice Device { get; }
    /// <summary>How many 512-byte sectors it has.</summary>
    public ulong Capacity { get; }
    /// <summary>The block size it works best with (a multiple of the sector size).</summary>
    public uint BlockSize { get; }
    public bool ReadOnly { get; }

    /// <summary>Reads count sectors from the first one.</summary>
    public async Task<byte[]> ReadAsync(ulong sector, int count)
    {
        CheckRange(sector, count);
        using var data = new DmaBuffer((ulong)count * SectorSize);
        await RequestAsync(RequestIn, sector, data, (uint)(count * SectorSize), deviceWrites: true);
        return data.Read(0, count * SectorSize);
    }

    /// <summary>Writes whole sectors from the first one.</summary>
    public async Task WriteAsync(ulong sector, byte[] bytes)
    {
        if (bytes.Length == 0 || bytes.Length % SectorSize != 0)
            throw new ArgumentException($"{bytes.Length} bytes aren't whole sectors");
        if (ReadOnly)
            throw new InvalidOperationException("the disk is read-only");
        CheckRange(sector, bytes.Length / SectorSize);
        using var data = new DmaBuffer((ulong)bytes.Length);
        data.Write(0, bytes);
        await RequestAsync(RequestOut, sector, data, (uint)bytes.Length, deviceWrites: false);
    }

    /// <summary>Has what's been written reach the disk (if the device caches writes and says it can flush).</summary>
    public Task FlushAsync() =>
        Device.HasFeature(VirtioBlockDriver.FeatureFlush) ? RequestAsync(RequestFlush, 0, null, 0, deviceWrites: false) : Task.CompletedTask;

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
        await Device.Queues[0].SubmitAsync(chain.ToArray());
        byte status = header.ReadByte(16);
        if (status != StatusOk)
            throw new InvalidOperationException(status switch
            {
                StatusIoError => $"I/O error at sector {sector}",
                StatusUnsupported => $"request type {type} isn't supported",
                _ => $"request failed with status {status}",
            });
    }

    private void CheckRange(ulong sector, int count)
    {
        if (count <= 0 || sector >= Capacity || (ulong)count > Capacity - sector)
            throw new ArgumentOutOfRangeException(nameof(sector), $"sectors {sector}+{count} of a {Capacity}-sector disk");
    }
}

internal sealed class VirtioBlockDriver : VirtioDriver
{
    public const ulong FeatureReadOnly = 1UL << 5, FeatureBlockSize = 1UL << 6, FeatureFlush = 1UL << 9;

    /// <summary>The disks started.</summary>
    public static List<VirtioBlockDevice> Disks { get; } = new();

    public override string Name => "virtio-blk";
    protected override VirtioDeviceType DeviceType => VirtioDeviceType.Block;
    protected override ulong WantedFeatures => FeatureReadOnly | FeatureBlockSize | FeatureFlush;
    protected override int QueueCount => 1;

    protected override Task StartAsync(VirtioDevice device)
    {
        var disk = new VirtioBlockDevice(device);
        Serial.WriteLine($"csos: virtio-blk: {device.Transport.Device.Path} ({device.Transport.InterruptDescription}): {disk.Capacity} sectors ({disk.Capacity * VirtioBlockDevice.SectorSize / 1024} KiB){(disk.ReadOnly ? ", read-only" : "")}");
        Disks.Add(disk);
        return Task.CompletedTask;
    }
}
