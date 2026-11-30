using System.Collections.Generic;
using Csos.Acpi;
using Csos.Kernel.Devices;
using Csos.Kernel.Drivers;
using Csos.Kernel.Interrupts;
using Csos.Kernel.Pci;

namespace Csos.Kernel.Acpi;

/// <summary>A device's companion in the ACPI namespace: the namespace's device for it.</summary>
internal sealed class AcpiFirmwareNode(AcpiNode node) : FirmwareNode
{
    public AcpiNode Node { get; } = node;

    /// <summary>The device's companion in the namespace; null if it has none.</summary>
    public static AcpiNode Of(Device device) => (device.FirmwareNode as AcpiFirmwareNode)?.Node;

    public override string ToString() => $"ACPI {Node.Path}";
}

/// <summary>
/// What the ACPI namespace says about a PCI bus, from its bridge's device there (the scope): each
/// function's companion is the device in the scope with its _ADR, whose own devices (an ISA
/// bridge's keyboard and serial ports) go under the function; and the scope's routing table
/// (_PRT), if it has one, routes the bus's interrupt pins.
/// </summary>
internal sealed class AcpiPciBus(AmlInterpreter aml, AcpiNode scope) : PciBusFirmware
{
    private Dictionary<uint, AcpiNode> _companions;
    private List<PciRoutingEntry> _table;
    private bool _tableRead;

    public override void Found(PciFunction function)
    {
        _companions ??= Companions();
        var address = function.Address;
        if (!_companions.TryGetValue((uint)address.Device << 16 | address.Function, out var companion))
            _companions.TryGetValue((uint)address.Device << 16 | 0xFFFF, out companion);
        if (companion != null)
            function.FirmwareNode = new AcpiFirmwareNode(companion);
    }

    public override PciBusFirmware Behind(PciFunction bridge) =>
        AcpiFirmwareNode.Of(bridge) is { } companion ? new AcpiPciBus(aml, companion) : null;

    public override void Added(PciFunction function)
    {
        if (AcpiFirmwareNode.Of(function) is { } companion)
            AcpiEnumerator.AddChildren(companion, function, underPci: true);
    }

    public override bool TryRoute(PciAddress address, int pin, out IrqResource interrupt)
    {
        interrupt = null;
        var table = Table();
        if (table == null)
            return false;
        foreach (var entry in table)
        {
            if (entry.Device != address.Device || entry.Pin != pin)
                continue;
            try
            {
                var route = aml.RouteInterrupt(entry);
                var configuration = new IrqConfiguration(route.LevelTriggered ? TriggerMode.Level : TriggerMode.Edge, route.ActiveLow ? Polarity.Low : Polarity.High);
                interrupt = AcpiEnumerator.Interrupt(route.Interrupt, isa: false, configuration, route.Shared);
                if (interrupt == null)
                    Serial.WriteLine($"csos: pci: {address}'s interrupt is GSI {route.Interrupt}, which no interrupt controller has");
            }
            catch (AmlException e)
            {
                Serial.WriteLine($"csos: pci: {address}'s interrupt can't be routed: {e.Message}");
            }
            break;
        }
        return true;
    }

    private List<PciRoutingEntry> Table()
    {
        if (_tableRead)
            return _table;
        _tableRead = true;
        try
        {
            _table = aml.RoutingTable(scope);
        }
        catch (AmlException e)
        {
            Serial.WriteLine($"csos: pci: {scope.Path}._PRT failed: {e.Message}");
        }
        return _table;
    }

    /// <summary>The devices in the scope by their _ADR (device in the high word, function in the low; 0xFFFF for all of them).</summary>
    private Dictionary<uint, AcpiNode> Companions()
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
