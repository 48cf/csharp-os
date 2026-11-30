using System;
using System.Collections.Generic;
using Csos.Acpi;
using Csos.Kernel.Acpi;
using Csos.Kernel.Devices;
using Csos.Kernel.Drivers;

namespace Csos.Kernel.Pci;

/// <summary>
/// Where a PCI segment's buses meet the rest of the machine: the ACPI namespace's host bridge
/// (PNP0A08, PNP0A03), the device tree's (pci-host-ecam-generic), or, for an ECAM region no host
/// bridge in ACPI claims, just the region. Its first bus's functions are its children.
/// </summary>
internal sealed class PciHostBridge : Device
{
    public PciHostBridge(EcamRegion region, ushort segment, byte bus, AcpiNode companion)
    {
        Region = region;
        Segment = segment;
        Bus = bus;
        AcpiCompanion = companion;
    }

    /// <summary>The configuration space of its buses; null if the MCFG doesn't have them.</summary>
    public EcamRegion Region { get; }
    public ushort Segment { get; }
    public byte Bus { get; }
    /// <summary>The device tree's node for it, whose interrupt-map routes its functions' INTx; null if it isn't the device tree's.</summary>
    public Csos.Fdt.FdtNode Node { get; init; }

    public override string Name =>
        AcpiCompanion != null ? AcpiEnumerator.ShortName(AcpiCompanion)
        : Node != null ? Node.Name
        : $"pci{Segment:x4}:{Bus:x2}";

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
    private static readonly List<EcamRegion> s_claimed = new();

    /// <summary>How many functions have been found.</summary>
    public static int Functions { get; private set; }

    /// <summary>The ECAM region with the segment's bus; null if there's none.</summary>
    public static EcamRegion RegionFor(ushort segment, byte bus)
    {
        Mcfg.Initialize();
        foreach (var region in Mcfg.Regions)
        {
            if (region.Segment == segment && region.Contains(bus))
                return region;
        }
        return null;
    }

    /// <summary>
    /// Scans the host bridge's buses, adding the functions under it. With the ACPI namespace,
    /// each function gets its device there (the one in its bridge's scope with its _ADR), and
    /// addAcpiChildren adds that device's own devices under the function.
    /// </summary>
    public static void ScanHostBridge(PciHostBridge host, AmlInterpreter aml, Action<AcpiNode, Device> addAcpiChildren)
    {
        if (host.Region == null)
            return;
        s_claimed.Add(host.Region);
        ScanBus(host.Region, host.Bus, host, host.AcpiCompanion, aml, addAcpiChildren, depth: 0);
    }

    /// <summary>Adds a host bridge for each ECAM region no ACPI host bridge claimed, and scans it.</summary>
    public static void EnumerateUnclaimed()
    {
        Mcfg.Initialize();
        foreach (var region in Mcfg.Regions)
        {
            if (s_claimed.Contains(region))
                continue;
            var host = new PciHostBridge(region, region.Segment, region.StartBus, null);
            DeviceTree.Add(DeviceTree.Root, host);
            s_claimed.Add(region);
            ScanBus(region, region.StartBus, host, null, null, null, depth: 0);
        }
    }

    /// <summary>Adds the bus's functions under the parent (its bridge), and what's behind any bridges among them.</summary>
    private static void ScanBus(EcamRegion region, byte bus, Device parent, AcpiNode scope, AmlInterpreter aml, Action<AcpiNode, Device> addAcpiChildren, int depth)
    {
        var companions = scope != null ? Companions(scope, aml) : null;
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
                AcpiNode companion = null;
                if (companions != null && !companions.TryGetValue((uint)device << 16 | function, out companion))
                    companions.TryGetValue((uint)device << 16 | 0xFFFF, out companion);
                pci.AcpiCompanion = companion;
                if (pci.InterruptPin is >= 1 and <= 4)
                {
                    try
                    {
                        pci.LegacyInterrupt = PciInterruptRouting.Route(aml, parent, pci.Address, pci.InterruptPin);
                        if (pci.LegacyInterrupt != null)
                            pci.AddResource(pci.LegacyInterrupt);
                    }
                    catch (AmlException e)
                    {
                        Serial.WriteLine($"csos: pci: {pci.Address}'s interrupt can't be routed: {e.Message}");
                    }
                }
                DeviceTree.Add(parent, pci);
                Functions++;
                // A bridge's secondary bus is always higher than its own bus; a misprogrammed
                // one (or one not set up: 0) mustn't send the scan round in circles.
                if (pci.IsBridge && pci.SecondaryBus > bus && region.Contains(pci.SecondaryBus) && depth < 255)
                    ScanBus(region, pci.SecondaryBus, pci, companion, aml, addAcpiChildren, depth + 1);
                if (companion != null)
                    addAcpiChildren(companion, pci);
                if (function == 0 && !pci.IsMultiFunction)
                    break;
            }
        }
    }

    /// <summary>The devices in the scope by their _ADR (device in the high word, function in the low; 0xFFFF for all of them).</summary>
    private static Dictionary<uint, AcpiNode> Companions(AcpiNode scope, AmlInterpreter aml)
    {
        var companions = new Dictionary<uint, AcpiNode>();
        foreach (var child in scope.Children)
        {
            if (child.Object is not AmlDevice || child.Child("_ADR") is not { } adr)
                continue;
            try
            {
                uint address = (uint)aml.EvaluateInteger(adr);
                if (!companions.ContainsKey(address))
                    companions[address] = child;
            }
            catch (AmlException e)
            {
                Serial.WriteLine($"csos: acpi: {adr.Path} failed: {e.Message}");
            }
        }
        return companions;
    }
}
