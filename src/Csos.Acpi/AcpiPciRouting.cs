using System.Collections.Generic;

namespace Csos.Acpi;

/// <summary>
/// A _PRT entry: where a PCI device's interrupt pin goes. Either straight to a GSI, or to an
/// interrupt link device (PNP0C0F), whose _CRS says which interrupt it's routed to.
/// </summary>
public sealed class PciRoutingEntry(uint device, int pin, AcpiNode link, uint sourceIndex)
{
    /// <summary>The device on the bridge's bus (the entry's address is the device in its high word, 0xFFFF in its low: any function).</summary>
    public uint Device { get; } = device;
    /// <summary>0 to 3: INTA# to INTD#.</summary>
    public int Pin { get; } = pin;
    /// <summary>The link device; null if the pin is wired straight to a GSI.</summary>
    public AcpiNode Link { get; } = link;
    /// <summary>Without a link: the GSI. With one: which of the link's interrupts (almost always 0).</summary>
    public uint SourceIndex { get; } = sourceIndex;
}

/// <summary>Where a PCI interrupt ends up: an interrupt number, and how it signals.</summary>
public sealed class PciInterruptRoute(uint interrupt, bool levelTriggered, bool activeLow, bool shared)
{
    /// <summary>A GSI (with the 8259s, an IRQ: their GSIs are their IRQs).</summary>
    public uint Interrupt { get; } = interrupt;
    public bool LevelTriggered { get; } = levelTriggered;
    public bool ActiveLow { get; } = activeLow;
    public bool Shared { get; } = shared;
    public override string ToString() => $"{Interrupt} ({(LevelTriggered ? "level" : "edge")}, active {(ActiveLow ? "low" : "high")}{(Shared ? ", shared" : "")})";
}

public sealed partial class AmlInterpreter
{
    /// <summary>
    /// The bridge's PCI routing table (_PRT, which may depend on the interrupt model _PIC set);
    /// null if it has none (its devices' pins are swizzled onto its own, as a PCI-to-PCI
    /// bridge's are). Entries that don't make sense are skipped.
    /// </summary>
    public List<PciRoutingEntry> RoutingTable(AcpiNode bridge)
    {
        var prt = bridge.Child("_PRT");
        if (prt == null)
            return null;
        var table = Evaluate(prt) as AmlPackage ?? throw new AmlException($"{prt.Path} isn't a package");
        var entries = new List<PciRoutingEntry>();
        foreach (var element in table.Elements)
        {
            // Each entry: address, pin, source (a link device, or 0), source index.
            if (element is not AmlPackage entry || entry.Elements.Length < 4)
                continue;
            if (entry.Elements[0] is not AmlInteger address || entry.Elements[1] is not AmlInteger pin || pin.Value > 3)
                continue;
            AcpiNode link = null;
            switch (entry.Elements[2])
            {
                case AmlReference reference:
                    link = reference.Target;
                    if (link == null)
                        continue;
                    break;
                case AmlString name:
                    link = AcpiNamespace.Find(bridge, name.Value);
                    if (link == null)
                        continue;
                    break;
                case AmlInteger { Value: 0 }:
                    break;
                default:
                    continue;
            }
            if (entry.Elements[3] is not AmlInteger index)
                continue;
            entries.Add(new PciRoutingEntry((uint)(address.Value >> 16) & 0xFFFF, (int)pin.Value, link, (uint)index.Value));
        }
        return entries;
    }

    /// <summary>
    /// Where the entry's interrupt goes. A GSI wired straight is level-triggered, active low and
    /// shared, as PCI's are. A link device's is the interrupt its _CRS says; a link that's
    /// disabled is routed first (_SRS) to the first interrupt its _PRS offers.
    /// </summary>
    public PciInterruptRoute RouteInterrupt(PciRoutingEntry entry)
    {
        if (entry.Link == null)
            return new PciInterruptRoute(entry.SourceIndex, levelTriggered: true, activeLow: true, shared: true);
        var link = entry.Link;
        var current = FirstInterrupt(CurrentResources(link));
        bool enabled = (Status(link) & DeviceStatus.Enabled) != 0;
        if (!enabled || current == null || current.Interrupts.Length == 0 || current.Interrupts[0] == 0)
        {
            var srs = link.Child("_SRS");
            var prs = link.Child("_PRS");
            var possible = prs == null ? null : FirstInterrupt(AcpiResources.Parse((Evaluate(prs) as AmlBuffer ?? throw new AmlException($"{prs.Path} isn't a buffer")).Data));
            if (srs == null || possible == null || possible.Interrupts.Length == 0)
                throw new AmlException($"{link.Path} isn't routed, and can't be (no _SRS, or nothing in _PRS)");
            var chosen = new AcpiInterrupt(new[] { possible.Interrupts[0] }, possible.Extended, possible.LevelTriggered, possible.ActiveLow, possible.Shared, consumer: true);
            Evaluate(srs, new AmlBuffer(AcpiResources.Encode(chosen)));
            current = FirstInterrupt(CurrentResources(link));
            if (current == null || current.Interrupts.Length == 0)
                throw new AmlException($"{link.Path} has no interrupt after _SRS");
        }
        uint number = entry.SourceIndex < current.Interrupts.Length ? current.Interrupts[entry.SourceIndex] : current.Interrupts[0];
        return new PciInterruptRoute(number, current.LevelTriggered, current.ActiveLow, current.Shared);
    }

    private static AcpiInterrupt FirstInterrupt(List<AcpiResource> resources)
    {
        foreach (var resource in resources)
        {
            if (resource is AcpiInterrupt interrupt)
                return interrupt;
        }
        return null;
    }
}
