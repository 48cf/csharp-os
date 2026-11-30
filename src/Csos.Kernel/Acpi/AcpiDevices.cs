using System.Collections.Generic;
using Csos.Acpi;
using Csos.Kernel.Devices;
using Csos.Kernel.Drivers;
using Csos.Kernel.Interrupts;
using Csos.Kernel.Pci;

namespace Csos.Kernel.Acpi;

/// <summary>
/// A device the ACPI namespace describes (a PnP device: the keyboard, a serial port, the HPET,
/// ...; or a processor): its IDs, and the resources its _CRS says it uses.
/// </summary>
internal sealed class AcpiDevice : Device
{
    private readonly string _description;

    public AcpiDevice(AcpiNode node, AmlInterpreter aml)
    {
        Node = node;
        HardwareId = TryOr(() => aml.HardwareId(node), null, node, "_HID");
        CompatibleIds = TryOr(() => aml.CompatibleIds(node), new string[0], node, "_CID");
        var uid = node.Child("_UID");
        UniqueId = uid == null ? null : TryOr(() => aml.Evaluate(uid) is AmlString s ? s.Value : aml.EvaluateInteger(uid).ToString(), null, node, "_UID");
        AcpiEnumerator.AddResources(this, TryOr(() => aml.CurrentResources(node), new List<AcpiResource>(), node, "_CRS"));

        string text = HardwareId ?? (node.Object is AmlProcessor processor ? $"processor {processor.Id}" : "");
        if (CompatibleIds.Length > 0)
            text += (text.Length > 0 ? " " : "") + "(" + string.Join(" ", CompatibleIds) + ")";
        if (UniqueId != null)
            text += $", UID {UniqueId}";
        _description = text;
    }

    public AcpiNode Node { get; }
    public string HardwareId { get; }
    public string[] CompatibleIds { get; }
    public string UniqueId { get; }

    /// <summary>Its NameSeg, without the '_'s that pad it: "KBD".</summary>
    public override string Name => AcpiEnumerator.ShortName(Node);

    public override string Description => _description;

    /// <summary>Whether its _HID or one of its _CID's IDs is the ID.</summary>
    public override bool HasId(string id)
    {
        if (HardwareId == id)
            return true;
        foreach (string cid in CompatibleIds)
        {
            if (cid == id)
                return true;
        }
        return false;
    }

    private static T TryOr<T>(System.Func<T> evaluate, T fallback, AcpiNode node, string what)
    {
        try
        {
            return evaluate();
        }
        catch (AmlException e)
        {
            Serial.WriteLine($"csos: acpi: {node.Path}.{what} failed: {e.Message}");
            return fallback;
        }
    }
}

/// <summary>
/// Adds the ACPI namespace's devices to the device tree, where _STA says they're there: under
/// the device of the scope they're in. A PCI host bridge's buses are scanned there, each
/// function matched with the namespace's device for it (by _ADR), whose own devices (an ISA
/// bridge's keyboard and serial ports) go under the function.
/// </summary>
internal static class AcpiEnumerator
{
    private static readonly List<EcamRegion> s_claimed = new();
    private static AmlInterpreter s_aml;

    public static int Devices { get; private set; }

    public static void Enumerate(AmlInterpreter aml)
    {
        s_aml = aml;
        AddChildren(aml.Namespace.Root, DeviceTree.Root, underPci: false);
    }

    /// <summary>
    /// Adds the devices in the scope under the parent. Under PCI, a device with _ADR is a PCI
    /// function's (found by scanning the bus), and is left to the PCI enumerator.
    /// </summary>
    public static void AddChildren(AcpiNode scope, Device parent, bool underPci)
    {
        // By index: evaluating methods may make (and remove) temporary objects.
        for (int i = 0; i < scope.Children.Count; i++)
        {
            var node = scope.Children[i];
            if (node.Object is AmlScope || (node.Parent.Parent == null && node.NameText == "_SB_"))
            {
                AddChildren(node, parent, underPci);
                continue;
            }
            if (node.Object is not (AmlDevice or AmlProcessor))
                continue;
            DeviceStatus status;
            try
            {
                status = s_aml.Status(node);
            }
            catch (AmlException e)
            {
                Serial.WriteLine($"csos: acpi: {node.Path}._STA failed: {e.Message}");
                continue;
            }
            bool present = (status & DeviceStatus.Present) != 0;
            if (!present && (status & DeviceStatus.Functioning) == 0)
                continue;
            if (underPci && node.Child("_ADR") != null)
                continue;
            if (!present)
            {
                // Not there itself, but working, with children that may be.
                AddChildren(node, parent, underPci);
                continue;
            }
            if (IsPciRootBridge(node))
            {
                AddHostBridge(node, parent);
                continue;
            }
            var device = new AcpiDevice(node, s_aml);
            DeviceTree.Add(parent, device);
            Devices++;
            AddChildren(node, device, underPci: false);
        }
    }

    private static bool IsPciRootBridge(AcpiNode node)
    {
        try
        {
            return s_aml.IsPciRootBridge(node);
        }
        catch (AmlException)
        {
            return false;
        }
    }

    /// <summary>A PCI host bridge: its buses scanned (through ECAM, if the MCFG has its segment and bus), with the functions matched to the namespace's devices.</summary>
    private static void AddHostBridge(AcpiNode node, Device parent)
    {
        ulong segment = 0, bus = 0;
        List<AcpiResource> resources;
        try
        {
            segment = node.Child("_SEG") is { } seg ? s_aml.EvaluateInteger(seg) : 0;
            bus = node.Child("_BBN") is { } bbn ? s_aml.EvaluateInteger(bbn) : 0;
            resources = s_aml.CurrentResources(node);
        }
        catch (AmlException e)
        {
            Serial.WriteLine($"csos: acpi: PCI host bridge {node.Path}: {e.Message}");
            resources = new List<AcpiResource>();
        }
        Mcfg.Initialize();
        var region = ConfigSpace.RegionFor((ushort)segment, (byte)bus);
        var host = new PciHostBridge(region, (ushort)segment, (byte)bus) { FirmwareName = ShortName(node), FirmwareNode = new AcpiFirmwareNode(node) };
        AddResources(host, resources);
        DeviceTree.Add(parent, host);
        Devices++;
        if (region != null)
            s_claimed.Add(region);
        PciEnumerator.Scan(host, new AcpiPciBus(s_aml, node));
        AddChildren(node, host, underPci: true);
    }

    /// <summary>Adds a host bridge for each ECAM region the MCFG lists that no host bridge in the namespace claimed (every region, without the namespace), and scans it.</summary>
    public static void AddUnclaimedHostBridges()
    {
        Mcfg.Initialize();
        foreach (var region in Mcfg.Regions)
        {
            if (s_claimed.Contains(region))
                continue;
            s_claimed.Add(region);
            var host = new PciHostBridge(region, region.Segment, region.StartBus);
            DeviceTree.Add(DeviceTree.Root, host);
            PciEnumerator.Scan(host, null);
        }
    }

    /// <summary>Adds what a _CRS lists to the device's resources: interrupts, I/O ports, memory, and a bridge's windows.</summary>
    public static void AddResources(Device device, List<AcpiResource> resources)
    {
        foreach (var resource in resources)
        {
            switch (resource)
            {
                case AcpiInterrupt irq when irq.Consumer:
                    var configuration = new IrqConfiguration(irq.LevelTriggered ? TriggerMode.Level : TriggerMode.Edge, irq.ActiveLow ? Polarity.Low : Polarity.High);
                    foreach (uint number in irq.Interrupts)
                    {
                        if (Interrupt(number, isa: !irq.Extended, configuration, irq.Shared) is { } interrupt)
                            device.AddResource(interrupt);
                        else
                            Serial.WriteLine($"csos: acpi: {device.Path}: no interrupt controller has {(irq.Extended ? "GSI" : "ISA IRQ")} {number}");
                    }
                    break;
                case AcpiIoPorts io when io.Length > 0:
                    device.AddResource(new IoPortResource(io.Minimum, io.Length));
                    break;
                case AcpiMemory memory when memory.Length > 0:
                    device.AddResource(new MemoryResource(memory.Minimum, memory.Length, prefetchable: false));
                    break;
                case AcpiAddressSpace space when space.Length > 0:
                    switch (space.Type)
                    {
                        case AcpiAddressSpaceType.Memory:
                            device.AddResource(new MemoryResource(space.Minimum + space.Translation, space.Length, space.Prefetchable, window: space.Producer));
                            break;
                        case AcpiAddressSpaceType.Io:
                            device.AddResource(new IoPortResource((ushort)(space.Minimum + space.Translation), (ushort)space.Length, window: space.Producer));
                            break;
                        case AcpiAddressSpaceType.BusNumber:
                            device.AddResource(new BusRangeResource((uint)space.Minimum, (uint)space.Maximum));
                            break;
                    }
                    break;
            }
        }
    }

    /// <summary>
    /// The interrupt with the number: an ISA IRQ (wired, and signaling, as the MADT says, whatever
    /// the configuration) or a GSI. Null if no controller has it.
    /// </summary>
    public static IrqResource Interrupt(uint number, bool isa, IrqConfiguration configuration, bool shared)
    {
        if (isa)
            return number < 16 && IsaIrqs.TryGet((int)number, out var pin, out var wired) ? new IrqResource(pin, wired, shared) : null;
        return GlobalIrqs.TryGet(number) is { } gsi ? new IrqResource(gsi, configuration, shared) : null;
    }

    /// <summary>A NameSeg without the '_'s that pad it ("KBD_" is "KBD"); "_SB_" keeps its first.</summary>
    public static string ShortName(AcpiNode node)
    {
        string name = node.NameText;
        int length = name.Length;
        while (length > 1 && name[length - 1] == '_')
            length--;
        return name.Substring(0, length);
    }
}
