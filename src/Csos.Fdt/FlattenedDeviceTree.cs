using System;
using System.Collections.Generic;

namespace Csos.Fdt;

/// <summary>A device tree blob that isn't one, or that's cut short or inconsistent.</summary>
public sealed class FdtException(string message) : Exception(message);

/// <summary>A range of physical memory the device tree says the kernel mustn't use (/memreserve/).</summary>
public readonly struct FdtReservation(ulong address, ulong size) : IEquatable<FdtReservation>
{
    public ulong Address { get; } = address;
    public ulong Size { get; } = size;

    public bool Equals(FdtReservation other) => Address == other.Address && Size == other.Size;
    public override bool Equals(object obj) => obj is FdtReservation other && Equals(other);
    public override int GetHashCode() => Address.GetHashCode() ^ Size.GetHashCode();
    public static bool operator ==(FdtReservation left, FdtReservation right) => left.Equals(right);
    public static bool operator !=(FdtReservation left, FdtReservation right) => !left.Equals(right);
    public override string ToString() => $"0x{Address:x}, 0x{Size:x} bytes";
}

/// <summary>
/// A device tree, read from its flattened form (a DTB, as the Devicetree Specification
/// describes it): what firmware passes the kernel to say what hardware there is, where its
/// registers are, and how its interrupts are wired. Nodes, properties and the strings they hold
/// are copied out of the blob, so it can go once it's been read.
/// </summary>
public sealed class FlattenedDeviceTree
{
    private const uint Magic = 0xd00dfeed;
    private const uint BeginNode = 1, EndNode = 2, Prop = 3, Nop = 4, End = 9;
    /// <summary>The oldest format the structure block can be read as here: 16 has a property's name inline.</summary>
    private const uint OldestCompatibleVersion = 16;

    private readonly Dictionary<uint, FdtNode> _byPhandle = new();
    private readonly List<FdtReservation> _reservations = new();

    private FlattenedDeviceTree() { }

    public FdtNode Root { get; private set; }

    /// <summary>The CPU that booted, by its ID (its reg in /cpus).</summary>
    public uint BootCpuId { get; private set; }

    public IReadOnlyList<FdtReservation> Reservations => _reservations;

    /// <summary>The size the header says the blob is (it may be padded past its last structure).</summary>
    public static uint TotalSize(ReadOnlySpan<byte> header)
    {
        if (header.Length < 8 || ReadU32(header, 0) != Magic)
            throw new FdtException("not a device tree blob (no magic)");
        return ReadU32(header, 4);
    }

    /// <summary>Reads a device tree from its blob.</summary>
    public static FlattenedDeviceTree Parse(ReadOnlySpan<byte> blob)
    {
        uint size = TotalSize(blob);
        if (blob.Length < 40 || size > blob.Length || size < 40)
            throw new FdtException($"the blob is {blob.Length} bytes, but its header says {size}");
        blob = blob.Slice(0, (int)size);
        uint structOffset = ReadU32(blob, 8), stringsOffset = ReadU32(blob, 12), reservationsOffset = ReadU32(blob, 16);
        uint lastCompatibleVersion = ReadU32(blob, 24);
        uint stringsSize = ReadU32(blob, 32), structSize = ReadU32(blob, 36);
        if (lastCompatibleVersion > OldestCompatibleVersion)
            throw new FdtException($"version {lastCompatibleVersion} of the format isn't supported");
        if (structOffset + (ulong)structSize > size || stringsOffset + (ulong)stringsSize > size || reservationsOffset >= size)
            throw new FdtException("a block runs past the end of the blob");

        var tree = new FlattenedDeviceTree { BootCpuId = ReadU32(blob, 28) };
        tree.ReadReservations(blob, (int)reservationsOffset);
        tree.ReadStructure(blob.Slice((int)structOffset, (int)structSize), blob.Slice((int)stringsOffset, (int)stringsSize));
        return tree;
    }

    private void ReadReservations(ReadOnlySpan<byte> blob, int offset)
    {
        for (; ; offset += 16)
        {
            if (offset + 16 > blob.Length)
                throw new FdtException("the memory reservations run past the end of the blob");
            ulong address = ReadU64(blob, offset), size = ReadU64(blob, offset + 8);
            if (address == 0 && size == 0)
                return;
            _reservations.Add(new FdtReservation(address, size));
        }
    }

    private void ReadStructure(ReadOnlySpan<byte> structure, ReadOnlySpan<byte> strings)
    {
        FdtNode current = null;
        int offset = 0;
        while (true)
        {
            if (offset + 4 > structure.Length)
                throw new FdtException("the structure block ends without an end token");
            uint token = ReadU32(structure, offset);
            offset += 4;
            switch (token)
            {
                case BeginNode:
                {
                    string name = ReadString(structure, offset, out int length);
                    offset = Align4(offset + length + 1);
                    var node = new FdtNode(this, current, name);
                    if (current == null)
                    {
                        if (Root != null)
                            throw new FdtException("the structure block has more than one root");
                        Root = node;
                    }
                    else
                    {
                        current.AddChild(node);
                    }
                    current = node;
                    break;
                }
                case EndNode:
                    if (current == null)
                        throw new FdtException("a node ends that never began");
                    current = current.Parent;
                    break;
                case Prop:
                {
                    if (current == null)
                        throw new FdtException("a property outside any node");
                    if (offset + 8 > structure.Length)
                        throw new FdtException("a property runs past the end of the structure block");
                    int length = (int)ReadU32(structure, offset), nameOffset = (int)ReadU32(structure, offset + 4);
                    offset += 8;
                    if (length < 0 || offset + length > structure.Length)
                        throw new FdtException("a property's value runs past the end of the structure block");
                    if (nameOffset < 0 || nameOffset >= strings.Length)
                        throw new FdtException("a property's name is outside the strings block");
                    var property = new FdtProperty(ReadString(strings, nameOffset, out _), structure.Slice(offset, length).ToArray());
                    current.AddProperty(property);
                    if (property.Name == "phandle" && property.Value.Length == 4)
                        _byPhandle[property.AsU32()] = current;
                    offset = Align4(offset + length);
                    break;
                }
                case Nop:
                    break;
                case End:
                    if (current != null)
                        throw new FdtException($"the structure block ends inside {current.Path}");
                    if (Root == null)
                        throw new FdtException("the structure block has no nodes");
                    return;
                default:
                    throw new FdtException($"unknown token 0x{token:x} in the structure block");
            }
        }
    }

    /// <summary>The node whose phandle (what other nodes refer to it by) this is; null if none.</summary>
    public FdtNode NodeByPhandle(uint phandle) => _byPhandle.TryGetValue(phandle, out var node) ? node : null;

    /// <summary>
    /// The node at a path ("/soc/serial@9000000"), or at an alias and a path from it
    /// ("serial0", "serial0/child"); a name without its unit address matches it if it's the only
    /// one ("/pl011"). Null if there's none.
    /// </summary>
    public FdtNode Find(string path)
    {
        if (path.Length == 0)
            return null;
        FdtNode node = Root;
        string[] parts = path.Split('/');
        if (path[0] != '/')
        {
            string alias = Root.Child("aliases")?.Property(parts[0])?.AsString();
            if (alias == null || alias.Length == 0 || alias[0] != '/')
                return null;
            node = Find(alias);
        }
        // parts[0] is "" for an absolute path, or the alias, which is done with.
        for (int i = 1; node != null && i < parts.Length; i++)
        {
            if (parts[i].Length > 0)
                node = node.Child(parts[i]);
        }
        return node;
    }

    /// <summary>/chosen: what the firmware chose for the kernel (its command line, its console).</summary>
    public FdtNode Chosen => Root.Child("chosen");

    /// <summary>The console's node, from /chosen's stdout-path ("serial0:115200n8": the part before the ':'); null if there's none.</summary>
    public FdtNode StdoutNode
    {
        get
        {
            string path = Chosen?.Property("stdout-path")?.AsString() ?? Chosen?.Property("linux,stdout-path")?.AsString();
            if (path == null)
                return null;
            int colon = path.IndexOf(':');
            return Find(colon < 0 ? path : path.Substring(0, colon));
        }
    }

    /// <summary>Every node, parents before their children.</summary>
    public IEnumerable<FdtNode> AllNodes()
    {
        var stack = new List<FdtNode> { Root };
        while (stack.Count > 0)
        {
            var node = stack[stack.Count - 1];
            stack.RemoveAt(stack.Count - 1);
            yield return node;
            for (int i = node.Children.Count - 1; i >= 0; i--)
                stack.Add(node.Children[i]);
        }
    }

    internal static uint ReadU32(ReadOnlySpan<byte> bytes, int offset) =>
        (uint)bytes[offset] << 24 | (uint)bytes[offset + 1] << 16 | (uint)bytes[offset + 2] << 8 | bytes[offset + 3];

    internal static ulong ReadU64(ReadOnlySpan<byte> bytes, int offset) =>
        (ulong)ReadU32(bytes, offset) << 32 | ReadU32(bytes, offset + 4);

    /// <summary>The NUL-terminated ASCII string at offset; length is its length, without the NUL.</summary>
    internal static string ReadString(ReadOnlySpan<byte> bytes, int offset, out int length)
    {
        int end = offset;
        while (end < bytes.Length && bytes[end] != 0)
            end++;
        if (end == bytes.Length)
            throw new FdtException("a string runs past the end of its block");
        length = end - offset;
        var chars = new char[length];
        for (int i = 0; i < length; i++)
            chars[i] = (char)bytes[offset + i];
        return new string(chars);
    }

    private static int Align4(int offset) => (offset + 3) & ~3;
}
