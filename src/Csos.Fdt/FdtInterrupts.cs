using System.Collections.Generic;

namespace Csos.Fdt;

/// <summary>
/// An interrupt, as the controller it arrives at names it: the controller's node, and the
/// specifier its binding defines (for a GIC: SPI or PPI, the number, and the trigger).
/// </summary>
public sealed class FdtInterrupt(FdtNode controller, uint[] specifier)
{
    public FdtNode Controller { get; } = controller;
    public uint[] Specifier { get; } = specifier;

    public override string ToString() => $"{Controller.Path} <{FdtInterrupts.Cells(Specifier)}>";
}

/// <summary>
/// The interrupt tree: which controller each device's interrupts go to. It needn't follow the
/// device tree: a node's interrupt parent is its interrupt-parent, or its parent's (and so on
/// up); interrupts-extended names a parent for each interrupt; and a nexus (a node with an
/// interrupt-map, a PCI host bridge, say) maps its children's interrupts to its parent's.
/// </summary>
public static class FdtInterrupts
{
    /// <summary>The controllers and specifiers of the node's interrupts (interrupts or interrupts-extended); empty if it has none.</summary>
    public static FdtInterrupt[] Of(FdtNode node)
    {
        var result = new List<FdtInterrupt>();
        uint[] unitAddress = UnitAddressOf(node);
        if (node.Property("interrupts-extended") is { } extended)
        {
            uint[] cells = extended.AsCells();
            for (int i = 0; i < cells.Length;)
            {
                var parent = node.Tree.NodeByPhandle(cells[i])
                    ?? throw new FdtException($"{node.Path}: interrupts-extended names phandle {cells[i]}, which no node has");
                int count = InterruptCells(parent);
                if (i + 1 + count > cells.Length)
                    throw new FdtException($"{node.Path}: interrupts-extended is cut short");
                result.Add(Resolve(parent, unitAddress, FdtNode.Slice(cells, i + 1, count), node));
                i += 1 + count;
            }
        }
        else if (node.Property("interrupts") is { } interrupts)
        {
            var parent = InterruptParent(node)
                ?? throw new FdtException($"{node.Path} has interrupts, but no interrupt parent");
            uint[] cells = interrupts.AsCells();
            int count = InterruptCells(parent);
            if (count == 0 || cells.Length % count != 0)
                throw new FdtException($"{node.Path}: interrupts isn't a whole number of {parent.Path}'s {count}-cell specifiers");
            for (int i = 0; i < cells.Length; i += count)
                result.Add(Resolve(parent, unitAddress, FdtNode.Slice(cells, i, count), node));
        }
        return result.ToArray();
    }

    /// <summary>
    /// Where an interrupt a child of nexus raises goes: the child's unit address (in the nexus's
    /// #address-cells; for PCI, the function's bus, device and function, in phys.hi, then two
    /// zero cells) and its specifier (for PCI, the pin, 1 to 4 for INTA to INTD), mapped through
    /// the nexus's interrupt-map, and any nexus above it, to a controller.
    /// </summary>
    public static FdtInterrupt Map(FdtNode nexus, uint[] unitAddress, uint[] specifier) => Resolve(nexus, unitAddress, specifier, nexus);

    /// <summary>
    /// The node's interrupt parent: the node its interrupt-parent names, or else its parent;
    /// and from there on, until a node that has #interrupt-cells. Null if there's none.
    /// </summary>
    public static FdtNode InterruptParent(FdtNode node)
    {
        var current = node;
        while (true)
        {
            var phandle = current.Property("interrupt-parent");
            var next = phandle != null ? node.Tree.NodeByPhandle(phandle.AsU32()) : current.Parent;
            if (next == null || next == current)
                return null;
            if (next.HasProperty("#interrupt-cells"))
                return next;
            current = next;
        }
    }

    /// <summary>Cells as device tree source writes them, separated by spaces. (Csos.CoreLib's string.Join only joins strings and objects.)</summary>
    internal static string Cells(uint[] cells)
    {
        string text = "";
        for (int i = 0; i < cells.Length; i++)
            text += (i == 0 ? "" : " ") + cells[i].ToString();
        return text;
    }

    private static int InterruptCells(FdtNode node) =>
        (int)(node.Property("#interrupt-cells")?.AsU32() ?? throw new FdtException($"{node.Path} has no #interrupt-cells"));

    /// <summary>The node's own unit address, as the cells of its reg's first address: what an interrupt-map matches it by.</summary>
    private static uint[] UnitAddressOf(FdtNode node)
    {
        var reg = node.Property("reg");
        if (reg == null || node.Parent == null)
            return new uint[0];
        uint[] cells = reg.AsCells();
        int count = node.Parent.AddressCells;
        return cells.Length < count ? new uint[0] : FdtNode.Slice(cells, 0, count);
    }

    /// <summary>Follows an interrupt from parent through nexuses' interrupt-maps to the controller that takes it.</summary>
    private static FdtInterrupt Resolve(FdtNode parent, uint[] unitAddress, uint[] specifier, FdtNode device)
    {
        for (int depth = 0; depth < 64; depth++)
        {
            if (parent.HasProperty("interrupt-controller"))
                return new FdtInterrupt(parent, specifier);
            var map = parent.Property("interrupt-map");
            if (map == null)
            {
                // Neither a controller nor a nexus: the interrupt passes through, as it is.
                parent = InterruptParent(parent)
                    ?? throw new FdtException($"{device.Path}: its interrupts reach {parent.Path}, which goes nowhere");
                continue;
            }
            (parent, unitAddress, specifier) = MapThrough(parent, map.AsCells(), unitAddress, specifier, device);
        }
        throw new FdtException($"{device.Path}: its interrupt goes round in circles");
    }

    /// <summary>One nexus's interrupt-map entry that matches (unitAddress, specifier), masked by its interrupt-map-mask.</summary>
    private static (FdtNode Parent, uint[] UnitAddress, uint[] Specifier) MapThrough(
        FdtNode nexus, uint[] map, uint[] unitAddress, uint[] specifier, FdtNode device)
    {
        int addressCells = nexus.AddressCells;
        if (!nexus.HasProperty("#address-cells"))
            addressCells = 0;
        int interruptCells = InterruptCells(nexus);
        if (specifier.Length != interruptCells)
            throw new FdtException($"{device.Path}: a {specifier.Length}-cell interrupt specifier for {nexus.Path}, whose are {interruptCells}");
        // What the child is matched by: its unit address, then its specifier, each masked.
        var key = new uint[addressCells + interruptCells];
        for (int i = 0; i < addressCells; i++)
            key[i] = i < unitAddress.Length ? unitAddress[i] : 0;
        for (int i = 0; i < interruptCells; i++)
            key[addressCells + i] = specifier[i];
        uint[] mask = nexus.Property("interrupt-map-mask")?.AsCells();
        if (mask != null && mask.Length != key.Length)
            throw new FdtException($"{nexus.Path}: interrupt-map-mask is {mask.Length} cells, not {key.Length}");
        for (int i = 0; i < key.Length; i++)
            key[i] &= mask?[i] ?? uint.MaxValue;

        for (int i = 0; i < map.Length;)
        {
            if (i + key.Length + 1 > map.Length)
                break;
            var parent = nexus.Tree.NodeByPhandle(map[i + key.Length])
                ?? throw new FdtException($"{nexus.Path}: interrupt-map names phandle {map[i + key.Length]}, which no node has");
            // The parent's unit address is as wide as its #address-cells, or nothing if it doesn't say.
            int parentAddressCells = parent.HasProperty("#address-cells") ? parent.AddressCells : 0;
            int parentInterruptCells = InterruptCells(parent);
            int next = i + key.Length + 1 + parentAddressCells + parentInterruptCells;
            if (next > map.Length)
                break;
            bool matches = true;
            for (int k = 0; k < key.Length; k++)
                matches &= map[i + k] == key[k];
            if (matches)
            {
                int at = i + key.Length + 1;
                return (parent, FdtNode.Slice(map, at, parentAddressCells), FdtNode.Slice(map, at + parentAddressCells, parentInterruptCells));
            }
            i = next;
        }
        throw new FdtException($"{device.Path}: {nexus.Path}'s interrupt-map has no entry for <{Cells(key)}>");
    }
}
