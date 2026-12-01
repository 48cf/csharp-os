using System;
using System.Threading.Tasks;
using Csos.Kernel.Devices;
using Csos.Kernel.Memory;

namespace Csos.Kernel.Scsi;

/// <summary>
/// What carries SCSI commands to logical units, however it does (USB mass storage wraps each in
/// a command block wrapper): the stack builds the commands, and the host only moves them, their
/// data, and their status. Its driver has <see cref="ScsiBus.ScanAsync"/> find its logical units.
/// </summary>
internal abstract class ScsiHost
{
    /// <summary>The host in the device tree: its logical units go under it.</summary>
    public abstract Device Device { get; }

    /// <summary>The most data a command may move.</summary>
    public abstract int MaxTransferLength { get; }

    /// <summary>
    /// Runs the command on the logical unit: completes with its status (CHECK CONDITION, with
    /// no sense data: the stack asks for it), and how much data moved. Throws if the command
    /// couldn't be carried at all.
    /// </summary>
    protected internal abstract Task<ScsiResult> ExecuteAsync(byte lun, ScsiRequest request);
}

/// <summary>
/// A logical unit: what SCSI commands go to (a disk, a CD drive), behind a host. It's in the
/// device tree under its host, named for its number ("lun0"), and drivers bind to it by its
/// peripheral device type, as INQUIRY said it.
/// </summary>
internal sealed class ScsiDevice : Device
{
    internal ScsiDevice(ScsiHost host, byte lun, byte[] inquiry)
    {
        Host = host;
        Lun = lun;
        PeripheralType = (byte)(inquiry[0] & 0x1F);
        Removable = (inquiry[1] & 0x80) != 0;
        Vendor = Text(inquiry, 8, 8);
        Product = Text(inquiry, 16, 16);
        Revision = Text(inquiry, 32, 4);
    }

    public ScsiHost Host { get; }
    public byte Lun { get; }
    /// <summary>What it is: 0 a direct-access device (a disk), 5 a CD/DVD drive, ...</summary>
    public byte PeripheralType { get; }
    /// <summary>Whether its medium can be removed (a USB stick says so too, often).</summary>
    public bool Removable { get; }
    public string Vendor { get; }
    public string Product { get; }
    public string Revision { get; }

    public override string Name => $"lun{Lun}";

    public override string Description
    {
        get
        {
            string name = (Vendor + " " + Product + " " + Revision).Trim();
            return $"SCSI {ScsiCommands.PeripheralTypeName(PeripheralType)}{(name.Length > 0 ? $" \"{name}\"" : "")}{(Removable ? ", removable" : "")}";
        }
    }

    /// <summary>
    /// Runs the command: completes with how many bytes of data moved. If it ends with CHECK
    /// CONDITION, asks for the sense data, and throws a <see cref="ScsiException"/> with it (unless
    /// it says the command succeeded after all).
    /// </summary>
    public async Task<int> ExecuteAsync(ScsiRequest request)
    {
        var result = await Host.ExecuteAsync(Lun, request);
        if (result.Status == ScsiResult.Good)
            return result.Transferred;
        if (result.Status != ScsiResult.CheckCondition)
            throw new ScsiException($"{Name}: {request}: status 0x{result.Status:x2}");
        var sense = await RequestSenseAsync();
        if (sense.IsSuccess)
            return result.Transferred;
        throw new ScsiException($"{Name}: {request}: {sense}", sense);
    }

    /// <summary>
    /// Runs the command, with a few bytes of data from the device (a reply, such as READ
    /// CAPACITY's): what it sent (up to length bytes), copied out of the memory it went to.
    /// </summary>
    public async Task<byte[]> ExecuteInAsync(byte[] cdb, int length)
    {
        var data = new IoBuffer(length);
        int transferred = await ExecuteAsync(new ScsiRequest(cdb, ScsiDirection.In, data.ScatterGather));
        return data.Span.Slice(0, transferred).ToArray();
    }

    /// <summary>Runs the command, without data.</summary>
    public Task ExecuteAsync(byte[] cdb) => ExecuteAsync(new ScsiRequest(cdb));

    /// <summary>REQUEST SENSE: why the last command ended with CHECK CONDITION.</summary>
    private async Task<ScsiSense> RequestSenseAsync()
    {
        var data = new IoBuffer(ScsiCommands.SenseLength);
        var result = await Host.ExecuteAsync(Lun, new ScsiRequest(ScsiCommands.RequestSense(), ScsiDirection.In, data.ScatterGather));
        if (result.Status != ScsiResult.Good)
            throw new ScsiException($"{Name}: REQUEST SENSE: status 0x{result.Status:x2}");
        return ScsiSense.Parse(data.Span.ToArray(), result.Transferred);
    }

    /// <summary>INQUIRY's text fields: ASCII, padded with spaces.</summary>
    private static string Text(byte[] bytes, int offset, int length)
    {
        var chars = new char[length];
        for (int i = 0; i < length; i++)
        {
            byte b = offset + i < bytes.Length ? bytes[offset + i] : (byte)' ';
            chars[i] = b is >= 0x20 and < 0x7F ? (char)b : ' ';
        }
        return new string(chars).Trim();
    }
}

/// <summary>Finds a host's logical units, and adds each to the device tree, where drivers bind to them by type.</summary>
internal static class ScsiBus
{
    /// <summary>
    /// Asks each logical unit, from 0 to count - 1, what it is (INQUIRY), and adds those that
    /// are there under the host. One that won't say is reported, and skipped.
    /// </summary>
    public static async Task ScanAsync(ScsiHost host, int count)
    {
        for (int lun = 0; lun < count; lun++)
        {
            var buffer = new IoBuffer(ScsiCommands.InquiryLength);
            try
            {
                var result = await host.ExecuteAsync((byte)lun, new ScsiRequest(ScsiCommands.Inquiry(), ScsiDirection.In, buffer.ScatterGather));
                if (result.Status != ScsiResult.Good || result.Transferred < 5)
                    throw new ScsiException($"status 0x{result.Status:x2}, {result.Transferred} bytes");
            }
            catch (Exception e)
            {
                // Not only ScsiExceptions: the host may have failed to carry it.
                Log.WriteLine($"csos: scsi: {host.Device.Path}: logical unit {lun}: INQUIRY failed: {e.Message}");
                continue;
            }
            byte[] data = buffer.Span.ToArray();
            // Peripheral qualifier 0: a device's connected to the unit; type 0x1F: none is.
            if (data[0] >> 5 != 0 || (data[0] & 0x1F) == 0x1F)
                continue;
            var device = new ScsiDevice(host, (byte)lun, data);
            DeviceTree.Add(host.Device, device);
            Log.WriteLine($"csos: scsi: {device.Path}: {device.Description}");
        }
    }
}
