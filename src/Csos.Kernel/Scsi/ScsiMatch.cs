using Csos.Kernel.Devices;

namespace Csos.Kernel.Scsi;

/// <summary>Matches SCSI logical units of the peripheral device type their INQUIRY data says (0: direct access, 5: CD/DVD...).</summary>
internal sealed class ScsiMatch(byte peripheralType) : DeviceMatch<ScsiDevice>
{
    public byte PeripheralType { get; } = peripheralType;

    protected override bool Accepts(ScsiDevice device) => device.PeripheralType == PeripheralType;
}
