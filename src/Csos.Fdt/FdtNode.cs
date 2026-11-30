using System;
using System.Collections.Generic;

namespace Csos.Fdt;

/// <summary>A property of a node: a name, and a value whose meaning the name gives.</summary>
public sealed class FdtProperty(string name, byte[] value)
{
    public string Name { get; } = name;
    /// <summary>The raw value: big-endian cells, NUL-terminated strings, or bytes.</summary>
    public byte[] Value { get; } = value;

    /// <summary>The value as one cell.</summary>
    public uint AsU32() => Value.Length == 4
        ? FlattenedDeviceTree.ReadU32(Value, 0)
        : throw new FdtException($"{Name} is {Value.Length} bytes, not a 32-bit cell");

    /// <summary>The value as big-endian cells.</summary>
    public uint[] AsCells()
    {
        if (Value.Length % 4 != 0)
            throw new FdtException($"{Name} is {Value.Length} bytes, not a whole number of cells");
        var cells = new uint[Value.Length / 4];
        for (int i = 0; i < cells.Length; i++)
            cells[i] = FlattenedDeviceTree.ReadU32(Value, i * 4);
        return cells;
    }

    /// <summary>The value as a string (the first, if it's a list).</summary>
    public string AsString() => Value.Length == 0 ? "" : FlattenedDeviceTree.ReadString(Value, 0, out _);

    /// <summary>The value as a list of strings, each NUL-terminated.</summary>
    public string[] AsStrings()
    {
        var strings = new List<string>();
        for (int offset = 0; offset < Value.Length;)
        {
            strings.Add(FlattenedDeviceTree.ReadString(Value, offset, out int length));
            offset += length + 1;
        }
        return strings.ToArray();
    }

    public override string ToString() => Name;
}

/// <summary>A range a node decodes, as the CPU addresses it.</summary>
public readonly struct FdtRegister(ulong address, ulong size) : IEquatable<FdtRegister>
{
    public ulong Address { get; } = address;
    public ulong Size { get; } = size;

    public bool Equals(FdtRegister other) => Address == other.Address && Size == other.Size;
    public override bool Equals(object obj) => obj is FdtRegister other && Equals(other);
    public override int GetHashCode() => Address.GetHashCode() ^ Size.GetHashCode();
    public static bool operator ==(FdtRegister left, FdtRegister right) => left.Equals(right);
    public static bool operator !=(FdtRegister left, FdtRegister right) => !left.Equals(right);
    public override string ToString() => $"0x{Address:x}, 0x{Size:x} bytes";
}

/// <summary>
/// A node of a device tree: a device, a bus, or something the firmware describes (/chosen,
/// /memory). Its name is its kind and, after an '@', its unit address ("serial@9000000").
/// </summary>
public sealed class FdtNode
{
    private readonly List<FdtNode> _children = new();
    private readonly List<FdtProperty> _properties = new();

    internal FdtNode(FlattenedDeviceTree tree, FdtNode parent, string name)
    {
        Tree = tree;
        Parent = parent;
        Name = name;
    }

    public FlattenedDeviceTree Tree { get; }
    /// <summary>The node above it; null for the root.</summary>
    public FdtNode Parent { get; }
    /// <summary>"serial@9000000"; the root's is "".</summary>
    public string Name { get; }
    public IReadOnlyList<FdtNode> Children => _children;
    public IReadOnlyList<FdtProperty> Properties => _properties;

    /// <summary>The name without its unit address: "serial".</summary>
    public string NodeName
    {
        get
        {
            int at = Name.IndexOf('@');
            return at < 0 ? Name : Name.Substring(0, at);
        }
    }

    /// <summary>The unit address, after the '@' ("9000000"); "" without one.</summary>
    public string UnitAddress
    {
        get
        {
            int at = Name.IndexOf('@');
            return at < 0 ? "" : Name.Substring(at + 1);
        }
    }

    /// <summary>"/pl011@9000000"; the root's is "/".</summary>
    public string Path => Parent == null ? "/" : (Parent.Parent == null ? "" : Parent.Path) + "/" + Name;

    internal void AddChild(FdtNode child) => _children.Add(child);
    internal void AddProperty(FdtProperty property) => _properties.Add(property);

    public FdtProperty Property(string name)
    {
        foreach (var property in _properties)
        {
            if (property.Name == name)
                return property;
        }
        return null;
    }

    public bool HasProperty(string name) => Property(name) != null;

    /// <summary>The child with the name; or, for a name without a unit address, the only child with that node name. Null if there's none.</summary>
    public FdtNode Child(string name)
    {
        FdtNode byNodeName = null;
        int byNodeNameCount = 0;
        foreach (var child in _children)
        {
            if (child.Name == name)
                return child;
            if (child.NodeName == name)
            {
                byNodeName = child;
                byNodeNameCount++;
            }
        }
        return name.IndexOf('@') < 0 && byNodeNameCount == 1 ? byNodeName : null;
    }

    /// <summary>What it's compatible with, most specific first ("arm,pl011", "arm,primecell").</summary>
    public string[] Compatible => Property("compatible")?.AsStrings() ?? new string[0];

    public bool IsCompatible(string compatible)
    {
        foreach (string c in Compatible)
        {
            if (c == compatible)
                return true;
        }
        return false;
    }

    /// <summary>Whether it's there to be used: its status is "okay" (or "ok"), or it has none.</summary>
    public bool IsEnabled
    {
        get
        {
            string status = Property("status")?.AsString();
            return status == null || status == "okay" || status == "ok";
        }
    }

    /// <summary>Its phandle, by which other nodes refer to it; 0 if it has none.</summary>
    public uint Phandle => Property("phandle")?.AsU32() ?? 0;

    /// <summary>How many cells its children's addresses take (#address-cells; 2 if it doesn't say).</summary>
    public int AddressCells => (int)(Property("#address-cells")?.AsU32() ?? 2);

    /// <summary>How many cells its children's sizes take (#size-cells; 1 if it doesn't say).</summary>
    public int SizeCells => (int)(Property("#size-cells")?.AsU32() ?? 1);

    /// <summary>
    /// The ranges its reg says it decodes, translated through its buses' ranges into the
    /// CPU's addresses. Empty without a reg; an entry a bus doesn't map to its parent's
    /// addresses throws.
    /// </summary>
    public FdtRegister[] Registers
    {
        get
        {
            var reg = Property("reg");
            if (reg == null || Parent == null)
                return new FdtRegister[0];
            int addressCells = Parent.AddressCells, sizeCells = Parent.SizeCells;
            uint[] cells = reg.AsCells();
            int entry = addressCells + sizeCells;
            if (entry == 0 || cells.Length % entry != 0)
                throw new FdtException($"{Path}: reg isn't a whole number of ({addressCells}, {sizeCells})-cell entries");
            var registers = new FdtRegister[cells.Length / entry];
            for (int i = 0; i < registers.Length; i++)
            {
                uint[] address = Slice(cells, i * entry, addressCells);
                ulong size = Combine(cells, i * entry + addressCells, sizeCells);
                registers[i] = new FdtRegister(Parent.TranslateToCpu(address, this), size);
            }
            return registers;
        }
    }

    /// <summary>
    /// A child's address, in this node's address space, as the CPU sees it: through this
    /// node's ranges, and its parent's, up to the root. A bus without ranges doesn't map its
    /// children's addresses into its parent's, which throws (child is only for the message).
    /// </summary>
    public ulong TranslateToCpu(uint[] address, FdtNode child)
    {
        var bus = this;
        while (bus.Parent != null)
        {
            var ranges = bus.Property("ranges");
            if (ranges == null)
                throw new FdtException($"{child.Path}: {bus.Path} has no ranges, so its children's addresses aren't the CPU's");
            if (ranges.Value.Length > 0)
                address = bus.TranslateToParent(address, ranges.AsCells(), child);
            bus = bus.Parent;
        }
        return Combine(address, 0, address.Length);
    }

    /// <summary>An address in this bus's space, translated by its ranges into its parent's.</summary>
    private uint[] TranslateToParent(uint[] address, uint[] ranges, FdtNode child)
    {
        int childCells = AddressCells, parentCells = Parent.AddressCells, sizeCells = SizeCells;
        int entry = childCells + parentCells + sizeCells;
        if (address.Length != childCells || ranges.Length % entry != 0)
            throw new FdtException($"{Path}: ranges doesn't fit its #address-cells and #size-cells");
        ulong offsetIn = Combine(address, 0, childCells);
        // Wider addresses say what space they're in, in their top cells, which must match; on
        // PCI, only phys.hi's space code (configuration, I/O, 32- or 64-bit memory) does: the
        // rest is the function and flags (prefetchable).
        bool pci = Property("device_type")?.AsString() == "pci";
        for (int i = 0; i < ranges.Length; i += entry)
        {
            bool sameSpace = true;
            for (int c = 0; c < childCells - 2; c++)
            {
                uint mask = pci && c == 0 ? PciSpaceCode : uint.MaxValue;
                sameSpace &= (ranges[i + c] & mask) == (address[c] & mask);
            }
            ulong start = Combine(ranges, i, childCells);
            ulong size = Combine(ranges, i + childCells + parentCells, sizeCells);
            if (!sameSpace || offsetIn < start || offsetIn - start >= size)
                continue;
            ulong parentAddress = Combine(ranges, i + childCells, parentCells) + (offsetIn - start);
            var translated = new uint[parentCells];
            for (int c = parentCells - 1; c >= 0; c--, parentAddress >>= 32)
                translated[c] = (uint)parentAddress;
            return translated;
        }
        throw new FdtException($"{child.Path}: {Path}'s ranges don't cover address 0x{offsetIn:x}");
    }

    /// <summary>phys.hi's bits saying which space a PCI address is in.</summary>
    public const uint PciSpaceCode = 0x0300_0000;

    /// <summary>Up to the last two of count cells from offset, as one number (wider addresses' top cells are flags, not address).</summary>
    internal static ulong Combine(uint[] cells, int offset, int count)
    {
        ulong value = 0;
        for (int i = count > 2 ? count - 2 : 0; i < count; i++)
            value = value << 32 | cells[offset + i];
        return value;
    }

    internal static uint[] Slice(uint[] cells, int offset, int count)
    {
        var slice = new uint[count];
        for (int i = 0; i < count; i++)
            slice[i] = cells[offset + i];
        return slice;
    }

    public override string ToString() => Path;
}
