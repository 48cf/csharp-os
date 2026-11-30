using Csos.Kernel.Acpi;
using Csos.Kernel.Devices;
using Csos.Kernel.Drivers;

namespace Csos.Kernel.Pci;

/// <summary>
/// Where a PCI segment's buses meet the rest of the machine: an ECAM region, whose first bus's
/// functions are its children. (ACPI's namespace describes host bridges too; until it's
/// read, the MCFG's regions stand in for them.)
/// </summary>
internal sealed class PciHostBridge(EcamRegion region) : Device
{
    public EcamRegion Region { get; } = region;

    public override string Name => $"pci{Region.Segment:x4}:{Region.StartBus:x2}";

    public override string Description => $"PCI host bridge: {Region}";
}

/// <summary>
/// Finds PCI functions, through ECAM: from each host bridge's first bus, depth first through
/// PCI-to-PCI bridges. The firmware has numbered the buses and assigned the BARs already;
/// enumerating doesn't change either.
/// </summary>
internal static unsafe class PciEnumerator
{
    /// <summary>Adds a host bridge to the device tree for each region the MCFG lists, and what's behind it; returns how many functions it found.</summary>
    public static int Enumerate()
    {
        Mcfg.Initialize();
        int functions = 0;
        foreach (var region in Mcfg.Regions)
        {
            var host = new PciHostBridge(region);
            DeviceTree.Add(DeviceTree.Root, host);
            functions += ScanBus(region, region.StartBus, host, depth: 0);
        }
        Serial.WriteLine($"csos: pci: {functions} functions, behind {Mcfg.Regions.Count} host bridge{(Mcfg.Regions.Count == 1 ? "" : "s")}");
        return functions;
    }

    /// <summary>Adds the bus's functions under the parent (its bridge), and what's behind any bridges among them; returns how many.</summary>
    private static int ScanBus(EcamRegion region, byte bus, Device parent, int depth)
    {
        int found = 0;
        for (byte device = 0; device < 32; device++)
        {
            for (byte function = 0; function < 8; function++)
            {
                byte* config = region.Function(bus, device, function);
                if (ConfigSpace.Read16(config, PciFunction.VendorIdRegister) == 0xFFFF)
                {
                    // Without function 0, a device has no others.
                    if (function == 0)
                        break;
                    continue;
                }
                var pci = new PciFunction(new PciAddress(region.Segment, bus, device, function), config);
                DeviceTree.Add(parent, pci);
                found++;
                // A bridge's secondary bus is always higher than its own bus; a misprogrammed
                // one (or one not set up: 0) mustn't send the scan round in circles.
                if (pci.IsBridge && pci.SecondaryBus > bus && region.Contains(pci.SecondaryBus) && depth < 255)
                    found += ScanBus(region, pci.SecondaryBus, pci, depth + 1);
                if (function == 0 && !pci.IsMultiFunction)
                    break;
            }
        }
        return found;
    }
}
