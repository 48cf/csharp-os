using System;
using System.Threading.Tasks;
using Csos.Kernel.Devices;
using Csos.Kernel.Memory;
using Csos.Kernel.Storage;
using Csos.Kernel.Tasks;

namespace Csos.Kernel.Scsi;

/// <summary>
/// A SCSI disk (a direct-access logical unit; or a CD/DVD drive's disc, read-only): a block
/// device, read and written with READ and WRITE (10, or 16 past what 10's fields hold), as many
/// blocks a command as the host moves at once. A command that runs into a unit attention (the
/// medium may have changed, the unit was reset) is tried again.
/// </summary>
internal sealed class ScsiDisk : BlockDevice
{
    /// <summary>How many times a command's tried, if each runs into something that may pass.</summary>
    private const int Attempts = 3;

    private readonly ScsiDevice _device;

    private ScsiDisk(ScsiDevice device, int blockSize, ulong blockCount, bool readOnly)
    {
        _device = device;
        BlockSize = blockSize;
        BlockCount = blockCount;
        ReadOnly = readOnly;
    }

    public override int BlockSize { get; }
    public override ulong BlockCount { get; }
    public override bool ReadOnly { get; }

    public override string Description => "SCSI disk, " + base.Description;

    /// <summary>
    /// Waits for the unit to be ready (TEST UNIT READY, until it is), then reads its capacity
    /// (READ CAPACITY 10, or 16 if it's too big for 10), and whether it's write-protected (MODE
    /// SENSE, if it answers it).
    /// </summary>
    public static async Task<ScsiDisk> OpenAsync(ScsiDevice device)
    {
        await RetryAsync(device, () => device.ExecuteAsync(ScsiCommands.TestUnitReady()), patient: true);

        byte[] capacity = await device.ExecuteInAsync(ScsiCommands.ReadCapacity10(), ScsiCommands.ReadCapacity10Length);
        if (capacity.Length < 8)
            throw new ScsiException($"{device.Name}: READ CAPACITY (10) gave {capacity.Length} bytes");
        ulong lastBlock = ScsiCommands.ReadBigEndian32(capacity, 0);
        uint blockSize = ScsiCommands.ReadBigEndian32(capacity, 4);
        if (lastBlock == 0xFFFF_FFFF)
        {
            capacity = await device.ExecuteInAsync(ScsiCommands.ReadCapacity16(), ScsiCommands.ReadCapacity16Length);
            if (capacity.Length < 12)
                throw new ScsiException($"{device.Name}: READ CAPACITY (16) gave {capacity.Length} bytes");
            lastBlock = ScsiCommands.ReadBigEndian64(capacity, 0);
            blockSize = ScsiCommands.ReadBigEndian32(capacity, 8);
        }
        if (blockSize < 512 || blockSize > (uint)device.Host.MaxTransferLength || (blockSize & (blockSize - 1)) != 0)
            throw new ScsiException($"{device.Name}: blocks of {blockSize} bytes");

        bool readOnly = device.PeripheralType == ScsiDiskDriver.CdDvd || await IsWriteProtectedAsync(device);
        return new ScsiDisk(device, (int)blockSize, lastBlock + 1, readOnly);
    }

    protected override Task ReadBlocksAsync(ulong firstBlock, ScatterGatherList buffer) => TransferAsync(write: false, firstBlock, buffer);

    protected override Task WriteBlocksAsync(ulong firstBlock, ScatterGatherList buffer) => TransferAsync(write: true, firstBlock, buffer);

    public override Task FlushAsync() =>
        RetryAsync(_device, () => _device.ExecuteAsync(ScsiCommands.SynchronizeCache10()));

    /// <summary>Reads or writes the blocks the list describes, as many to a command as the host moves at once (each a slice of the list).</summary>
    private async Task TransferAsync(bool write, ulong firstBlock, ScatterGatherList buffer)
    {
        int blocksPerCommand = _device.Host.MaxTransferLength / BlockSize;
        int totalBlocks = (int)(buffer.Length / (ulong)BlockSize);
        for (int done = 0; done < totalBlocks; done += blocksPerCommand)
        {
            int count = totalBlocks - done < blocksPerCommand ? totalBlocks - done : blocksPerCommand;
            var request = new ScsiRequest(ScsiCommands.ReadWrite(write, firstBlock + (ulong)done, (uint)count),
                write ? ScsiDirection.Out : ScsiDirection.In, buffer.Slice((ulong)done * (ulong)BlockSize, (ulong)count * (ulong)BlockSize));
            int transferred = 0;
            await RetryAsync(_device, async () => transferred = await _device.ExecuteAsync(request));
            if (transferred != request.Length)
                throw new ScsiException($"{_device.Name}: {request} of {count} blocks from {firstBlock + (ulong)done} moved {transferred} of {request.Length} bytes");
        }
    }

    /// <summary>Whether MODE SENSE's header says the medium's write-protected (WP, bit 7 of its device-specific parameter). A unit that doesn't answer isn't taken to be.</summary>
    private static async Task<bool> IsWriteProtectedAsync(ScsiDevice device)
    {
        try
        {
            byte[] header = await device.ExecuteInAsync(ScsiCommands.ModeSense6(), ScsiCommands.ModeSenseLength);
            return header.Length >= 3 && (header[2] & 0x80) != 0;
        }
        catch (ScsiException)
        {
            return false;
        }
    }

    /// <summary>
    /// Runs the command, again if it runs into a unit attention; and, if patient, while the
    /// unit is becoming ready (or not ready, for a few seconds), as a disk spinning up is.
    /// </summary>
    private static async Task RetryAsync(ScsiDevice device, Func<Task> command, bool patient = false)
    {
        int attempts = patient ? 50 : Attempts;
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                await command();
                return;
            }
            catch (ScsiException e) when (attempt < attempts && MayPass(e.Sense, patient))
            {
                if (e.Sense.Key == ScsiSenseKey.NotReady)
                    await Clock.Delay(100);
            }
        }
    }

    private static bool MayPass(ScsiSense sense, bool patient) =>
        sense.Key == ScsiSenseKey.UnitAttention ||
        (sense.Key == ScsiSenseKey.NotReady && sense.Code == 0x04 && (patient || sense.Qualifier == 0x01));
}

/// <summary>Drives SCSI disks and CD/DVD drives: each logical unit's medium is a block device under it.</summary>
[Driver]
internal sealed class ScsiDiskDriver : Driver<ScsiDevice>
{
    public const byte DirectAccess = 0x00, CdDvd = 0x05;

    public override string Name => "scsi-disk";

    public override DeviceMatch[] Matches { get; } = [new ScsiMatch(DirectAccess), new ScsiMatch(CdDvd)];

    protected override async Task StartAsync(ScsiDevice device)
    {
        var disk = await ScsiDisk.OpenAsync(device);
        await BlockDevices.AddAsync(device, disk);
    }
}
