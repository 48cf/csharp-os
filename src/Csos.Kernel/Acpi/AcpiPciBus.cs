using System.Collections.Generic;
using Csos.Acpi;
using Csos.Kernel.Devices;
using Csos.Kernel.Drivers;
using Csos.Kernel.Interrupts;
using Csos.Kernel.Pci;

namespace Csos.Kernel.Acpi;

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
        function.AcpiCompanion = companion;
    }

    public override PciBusFirmware Behind(PciFunction bridge) =>
        bridge.AcpiCompanion != null ? new AcpiPciBus(aml, bridge.AcpiCompanion) : null;

    public override void Added(PciFunction function)
    {
        if (function.AcpiCompanion != null)
            AcpiEnumerator.AddChildren(function.AcpiCompanion, function, underPci: true);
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
                interrupt = new IrqResource(route.Interrupt, isa: false, configuration, route.Shared);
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
