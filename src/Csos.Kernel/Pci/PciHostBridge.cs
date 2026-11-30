using Csos.Kernel.Devices;

namespace Csos.Kernel.Pci;

/// <summary>
/// Where a PCI segment's buses meet the rest of the machine: a host bridge the firmware
/// describes (in the ACPI namespace, or the device tree), or, for an ECAM region none claims,
/// just the region. Its first bus's functions are its children.
/// </summary>
internal sealed class PciHostBridge(EcamRegion region, ushort segment, byte bus) : Device
{
    /// <summary>The configuration space of its buses; null if the firmware doesn't say where it is.</summary>
    public EcamRegion Region { get; } = region;
    public ushort Segment { get; } = segment;
    public byte Bus { get; } = bus;
    /// <summary>What the firmware calls it ("PCI0", "pcie@10000000"); null to name it by its segment and bus.</summary>
    public string FirmwareName { get; init; }

    public override string Name => FirmwareName ?? $"pci{Segment:x4}:{Bus:x2}";

    public override string Description =>
        $"PCI host bridge: segment {Segment}, bus {Bus:x2}, " + (Region != null ? $"ECAM at 0x{Region.PhysicalBase:x}" : "no ECAM");
}

/// <summary>
/// Finds PCI functions, through ECAM: from a host bridge's first bus, depth first through
/// PCI-to-PCI bridges. The firmware has numbered the buses and assigned the BARs already;
/// enumerating doesn't change either.
/// </summary>
internal static unsafe class PciEnumerator
{
    /// <summary>How many functions have been found.</summary>
    public static int Functions { get; private set; }

    /// <summary>Scans the host bridge's buses, adding the functions under it; the firmware is what describes its first bus (null if nothing does).</summary>
    public static void Scan(PciHostBridge host, PciBusFirmware firmware)
    {
        if (host.Region == null)
            return;
        ScanBus(host.Region, host.Bus, new PciBus(host, firmware, null), depth: 0);
    }

    /// <summary>Adds the bus's functions under its bridge, and what's behind any bridges among them.</summary>
    private static void ScanBus(EcamRegion region, byte number, PciBus bus, int depth)
    {
        for (byte device = 0; device < 32; device++)
        {
            for (byte function = 0; function < 8; function++)
            {
                byte* config = region.Function(number, device, function);
                if (ConfigSpace.Read16(config, PciFunction.VendorIdRegister) == 0xFFFF)
                {
                    // Without function 0, a device has no others.
                    if (function == 0)
                        break;
                    continue;
                }
                var pci = new PciFunction(new PciAddress(region.Segment, number, device, function), config);
                bus.Firmware?.Found(pci);
                if (pci.InterruptPin is >= 1 and <= 4)
                {
                    pci.LegacyInterrupt = PciInterruptRouting.Route(bus, pci.Address, pci.InterruptPin);
                    if (pci.LegacyInterrupt != null)
                        pci.AddResource(pci.LegacyInterrupt);
                }
                DeviceTree.Add(bus.Bridge, pci);
                Functions++;
                // A bridge's secondary bus is always higher than its own bus; a misprogrammed
                // one (or one not set up: 0) mustn't send the scan round in circles.
                if (pci.IsBridge && pci.SecondaryBus > number && region.Contains(pci.SecondaryBus) && depth < 255)
                    ScanBus(region, pci.SecondaryBus, new PciBus(pci, bus.Firmware?.Behind(pci), bus), depth + 1);
                bus.Firmware?.Added(pci);
                if (function == 0 && !pci.IsMultiFunction)
                    break;
            }
        }
    }
}
