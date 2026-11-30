using System.Collections.Generic;
using Csos.Acpi;
using Csos.Fdt;
using Csos.Kernel.Devices;
using Csos.Kernel.Drivers;
using Csos.Kernel.Interrupts;

namespace Csos.Kernel.Pci;

/// <summary>
/// Where PCI functions' interrupt pins (INTA# to INTD#) go: the routing table (_PRT) of the
/// nearest bridge above that has one says, for its bus's devices; or, under a device tree's host
/// bridge, its interrupt-map. A PCI-to-PCI bridge without either passes its devices' pins on as
/// its own, swizzled: device d's pin p is the bridge's pin (p + d) mod 4.
/// </summary>
internal static class PciInterruptRouting
{
    private static readonly Dictionary<AcpiNode, List<PciRoutingEntry>> s_tables = new();
    private static readonly List<AcpiNode> s_withoutTable = new();

    /// <summary>
    /// The interrupt of the pin (1 to 4) of the function at the address, on the bus behind the
    /// parent (a bridge, or a host bridge); null if nothing routes it (no _PRT, no interrupt-map).
    /// </summary>
    public static IrqResource Route(AmlInterpreter aml, Device parent, PciAddress address, byte pin)
    {
        if (pin < 1 || pin > 4)
            return null;
        int p = pin - 1;
        var bus = parent;
        for (int depth = 0; depth < 32 && bus != null; depth++)
        {
            uint d = address.Device;
            if (bus is PciHostBridge { Node: { } node })
                return RouteThroughDeviceTree(node, address, p);
            var table = aml != null && bus.AcpiCompanion != null ? Table(aml, bus.AcpiCompanion) : null;
            if (table != null)
            {
                foreach (var entry in table)
                {
                    if (entry.Device != d || entry.Pin != p)
                        continue;
                    var route = aml.RouteInterrupt(entry);
                    var configuration = new IrqConfiguration(route.LevelTriggered ? TriggerMode.Level : TriggerMode.Edge, route.ActiveLow ? Polarity.Low : Polarity.High);
                    return new IrqResource(route.Interrupt, isa: false, configuration, route.Shared);
                }
                return null;
            }
            if (bus is not PciFunction bridge)
                return null;
            p = (p + (int)d) % 4;
            address = bridge.Address;
            bus = bridge.Parent;
        }
        return null;
    }

    /// <summary>
    /// A pin (0 to 3) of the function at the address, on the host bridge's bus, through the
    /// bridge's interrupt-map: matched by the function's unit address (its bus, device and
    /// function, in phys.hi) and the pin (1 to 4). Null if the map has no entry for it.
    /// </summary>
    private static IrqResource RouteThroughDeviceTree(FdtNode node, PciAddress address, int pin)
    {
        uint unit = (uint)address.Bus << 16 | (uint)address.Device << 11 | (uint)address.Function << 8;
        try
        {
            var (irqPin, configuration) = FdtDevices.Resolve(FdtInterrupts.Map(node, [unit, 0, 0], [(uint)pin + 1]));
            return irqPin != null ? new IrqResource(irqPin, configuration) : null;
        }
        catch (FdtException e)
        {
            Serial.WriteLine($"csos: pci: {address}'s interrupt can't be routed: {e.Message}");
            return null;
        }
    }

    private static List<PciRoutingEntry> Table(AmlInterpreter aml, AcpiNode scope)
    {
        if (s_tables.TryGetValue(scope, out var table))
            return table;
        if (s_withoutTable.Contains(scope))
            return null;
        try
        {
            table = aml.RoutingTable(scope);
        }
        catch (AmlException e)
        {
            Serial.WriteLine($"csos: pci: {scope.Path}._PRT failed: {e.Message}");
            table = null;
        }
        if (table != null)
            s_tables[scope] = table;
        else
            s_withoutTable.Add(scope);
        return table;
    }
}
