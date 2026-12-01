using System;
using Csos.Kernel.Devices;

namespace Csos.Kernel.Acpi;

/// <summary>
/// Matches the devices the ACPI namespace identifies by the ID, as their _HID or one of their
/// _CID's IDs: a PNP ID ("PNP0303": three letters and four hex digits) or an ACPI ID
/// ("LNRO0005": four letters or digits and four hex digits).
/// </summary>
internal sealed class AcpiId : DeviceMatch<AcpiDevice>
{
    public AcpiId(string id)
    {
        if (!IsValid(id))
            throw new ArgumentException($"\"{id}\" isn't a PNP or ACPI ID", nameof(id));
        Value = id;
    }

    /// <summary>The ID of one of the PC's standard devices, which are PNP's: Pnp(0x0303) is "PNP0303".</summary>
    public static AcpiId Pnp(ushort product) => new($"PNP{product:X4}");

    public string Value { get; }

    protected override bool Accepts(AcpiDevice device)
    {
        if (device.HardwareId == Value)
            return true;
        foreach (string id in device.CompatibleIds)
        {
            if (id == Value)
                return true;
        }
        return false;
    }

    public override string ToString() => Value;

    private static bool IsValid(string id)
    {
        if (id == null || id.Length is not (7 or 8))
            return false;
        int prefix = id.Length - 4;
        for (int i = 0; i < id.Length; i++)
        {
            char c = id[i];
            bool valid = i < prefix
                ? c is >= 'A' and <= 'Z' || (prefix == 4 && c is >= '0' and <= '9')
                : c is >= '0' and <= '9' or >= 'A' and <= 'F';
            if (!valid)
                return false;
        }
        return true;
    }
}
