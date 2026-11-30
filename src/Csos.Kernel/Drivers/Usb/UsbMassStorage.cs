using System;
using System.Threading.Tasks;
using Csos.Kernel.Devices;
using Csos.Kernel.Memory;
using Csos.Kernel.Scsi;
using Csos.Kernel.Tasks;
using Csos.Kernel.Usb;

namespace Csos.Kernel.Drivers.Usb;

/// <summary>
/// A USB mass storage interface that speaks Bulk-Only Transport: a SCSI host whose logical units
/// are behind its bulk endpoints. Each command goes out wrapped in a command block wrapper (CBW:
/// a signature, a tag, the data's length and direction, the logical unit, the command); then
/// its data goes out or comes in; then a command status wrapper (CSW) comes back, with the same
/// tag, how much data wasn't moved, and whether the command passed. One command at a time.
/// </summary>
/// <remarks>
/// When it goes wrong, as the transport's spec says: an endpoint that stalls in the data stage
/// has its halt cleared, and the CSW is read anyway; a CSW that stalls is read again, once; a
/// phase error, a CSW that isn't one, or a transfer that fails otherwise means the device is
/// reset (Bulk-Only Mass Storage Reset, then both endpoints' halts cleared), and the command fails.
/// </remarks>
internal sealed class UsbMassStorage : ScsiHost, IDisposable
{
    private const uint CbwSignature = 0x4342_5355, CswSignature = 0x5342_5355; // "USBC", "USBS"
    private const int CbwLength = 31, CswLength = 13;
    private const byte CswPassed = 0, CswFailed = 1, CswPhaseError = 2;

    // Class requests.
    private const byte BulkOnlyReset = 0xFF, GetMaxLun = 0xFE;

    /// <summary>The most data a command moves: a buffer of it, aligned to its size so no transfer crosses a 64 KiB boundary.</summary>
    private const int MaxTransfer = 64 * 1024;

    private readonly UsbInterface _interface;
    private readonly UsbEndpoint _in, _out;
    private readonly AsyncLock _lock = new();
    // The CBW, then (once it's out) the CSW; and the data.
    private readonly DmaBuffer _wrappers = new(CbwLength);
    private readonly DmaBuffer _data = new(MaxTransfer, MaxTransfer);
    private uint _tag;

    public UsbMassStorage(UsbInterface usbInterface)
    {
        _interface = usbInterface;
        _in = usbInterface.FindEndpoint(UsbTransferType.Bulk, isIn: true);
        _out = usbInterface.FindEndpoint(UsbTransferType.Bulk, isIn: false);
        if (_in == null || _out == null)
        {
            Dispose();
            throw new UsbException("it doesn't have a bulk IN and a bulk OUT endpoint");
        }
    }

    public override Device Device => _interface;

    public override int MaxTransferLength => MaxTransfer;

    /// <summary>GET MAX LUN: how many logical units it has. A device with one may stall it.</summary>
    public async Task<int> GetLogicalUnitCountAsync()
    {
        try
        {
            byte[] max = await _interface.ClassInAsync(GetMaxLun, 0, 1);
            return max.Length == 1 && max[0] < 16 ? max[0] + 1 : 1;
        }
        catch (UsbStallException)
        {
            return 1;
        }
    }

    protected internal override async Task<ScsiResult> ExecuteAsync(byte lun, ScsiRequest request)
    {
        if (request.Length > MaxTransfer)
            throw new ArgumentException($"{request} moves {request.Length} bytes, more than {MaxTransfer}");
        if (request.Cdb.Length is < 1 or > 16)
            throw new ArgumentException($"a {request.Cdb.Length}-byte command block");
        using (await _lock.LockAsync())
        {
            try
            {
                return await TransportAsync(lun, request);
            }
            catch (UsbException e) when (!_interface.UsbDevice.Disconnected)
            {
                await ResetRecoveryAsync();
                throw new ScsiException($"{request}: {e.Message}");
            }
            catch (UsbException e)
            {
                throw new ScsiException($"{request}: {e.Message}");
            }
        }
    }

    private async Task<ScsiResult> TransportAsync(byte lun, ScsiRequest request)
    {
        uint tag = ++_tag;
        bool isIn = request.Direction == ScsiDirection.In;
        _wrappers.WriteUInt32(0, CbwSignature);
        _wrappers.WriteUInt32(4, tag);
        _wrappers.WriteUInt32(8, (uint)request.Length);
        _wrappers.Write(12, [(byte)(isIn ? 0x80 : 0x00), lun, (byte)request.Cdb.Length]);
        var cdb = new byte[16];
        for (int i = 0; i < request.Cdb.Length; i++)
            cdb[i] = request.Cdb[i];
        _wrappers.Write(15, cdb);
        if (await _out.TransferAsync(_wrappers, CbwLength) != CbwLength)
            throw new UsbException("the command block wrapper didn't all go out");

        int transferred = 0;
        if (request.Length > 0)
        {
            var endpoint = isIn ? _in : _out;
            try
            {
                if (isIn)
                {
                    transferred = await _in.TransferAsync(_data, request.Length);
                    _data.CopyTo(0, request.Data, request.Offset, transferred);
                }
                else
                {
                    _data.CopyFrom(0, request.Data, request.Offset, request.Length);
                    transferred = await _out.TransferAsync(_data, request.Length);
                }
            }
            catch (UsbStallException)
            {
                // The device won't move (the rest of) the data: the CSW says why.
                await endpoint.ClearHaltAsync();
            }
        }

        byte[] status = await ReadStatusAsync();
        uint signature = Read32(status, 0), statusTag = Read32(status, 4), residue = Read32(status, 8);
        if (status.Length != CswLength || signature != CswSignature || statusTag != tag)
            throw new UsbException($"a command status wrapper of {status.Length} bytes, signature 0x{signature:x8}, tag {statusTag} (not {tag})");
        if (status[12] == CswPhaseError)
            throw new UsbException("phase error");
        if (status[12] != CswPassed && status[12] != CswFailed)
            throw new UsbException($"command status 0x{status[12]:x2}");
        // What it says it didn't move, if that's less than what it did.
        if (residue <= (uint)request.Length && request.Length - (int)residue < transferred)
            transferred = request.Length - (int)residue;
        return new ScsiResult(status[12] == CswPassed ? ScsiResult.Good : ScsiResult.CheckCondition, transferred);
    }

    /// <summary>The CSW: read again (once) if the IN endpoint stalls it, after clearing the halt.</summary>
    private async Task<byte[]> ReadStatusAsync()
    {
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                int read = await _in.TransferAsync(_wrappers, CswLength);
                return _wrappers.Read(0, read);
            }
            catch (UsbStallException) when (attempt == 1)
            {
                await _in.ClearHaltAsync();
            }
        }
    }

    /// <summary>Reset recovery: Bulk-Only Mass Storage Reset, then both endpoints' halts cleared. Failing that, there's nothing more to do.</summary>
    private async Task ResetRecoveryAsync()
    {
        try
        {
            await _interface.ClassOutAsync(BulkOnlyReset, 0);
            await _in.ClearHaltAsync();
            await _out.ClearHaltAsync();
        }
        catch (UsbException e)
        {
            Log.WriteLine($"csos: usb-storage: {_interface.Path}: reset recovery failed: {e.Message}");
        }
    }

    private static uint Read32(byte[] bytes, int offset) =>
        offset + 4 > bytes.Length ? 0 : (uint)(bytes[offset] | bytes[offset + 1] << 8 | bytes[offset + 2] << 16 | bytes[offset + 3] << 24);

    public void Dispose()
    {
        _wrappers.Dispose();
        _data.Dispose();
    }
}

/// <summary>Drives USB mass storage interfaces with SCSI commands over Bulk-Only Transport: a SCSI host, whose logical units it finds.</summary>
internal sealed class UsbMassStorageDriver : UsbDriver
{
    private const byte ScsiTransparent = 0x06, BulkOnly = 0x50;

    public override string Name => "usb-storage";

    protected override UsbMatch[] Ids { get; } = [UsbMatch.Class(UsbClasses.MassStorage, ScsiTransparent, BulkOnly)];

    protected override async Task StartAsync(UsbInterface device)
    {
        var host = new UsbMassStorage(device);
        await ScsiBus.ScanAsync(host, await host.GetLogicalUnitCountAsync());
    }
}
