using System;
using Csos.Kernel.Memory;

namespace Csos.Kernel.Network;

/// <summary>
/// A packet's bytes, as they go down the stack or up it. Going down, each layer prepends its
/// header in the room left in front of the payload (<see cref="Headroom"/> bytes, enough for
/// every header the stack writes); going up, each layer takes its header off the front, and
/// trims what's past its payload (Ethernet's padding, say). Its bytes are I/O memory, so the
/// adapter sends them, and receives into them, directly (<see cref="ScatterGather"/>).
/// </summary>
internal sealed class Packet
{
    /// <summary>The room a packet made for sending leaves in front of its payload: Ethernet's, IPv4's (with options) and UDP's headers fit.</summary>
    public const int Headroom = 128;

    private readonly IoBuffer _buffer;
    private int _start, _length;

    private Packet(IoBuffer buffer, int start, int length)
    {
        _buffer = buffer;
        _start = start;
        _length = length;
    }

    /// <summary>A packet for sending, with length bytes of payload (zeroed) and room for the headers in front.</summary>
    public static Packet Create(int length) => new Packet(new IoBuffer(Headroom + length), Headroom, length);

    /// <summary>A packet for sending, with a copy of the bytes as its payload.</summary>
    public static Packet Create(ReadOnlySpan<byte> payload)
    {
        var packet = Create(payload.Length);
        payload.CopyTo(packet.Bytes);
        return packet;
    }

    /// <summary>A packet received: length bytes of the buffer the adapter received it into, from the start, which it takes over.</summary>
    public static Packet Received(IoBuffer buffer, int start, int length)
    {
        if (start < 0 || length < 0 || length > buffer.Length - start)
            throw new ArgumentOutOfRangeException(nameof(length));
        return new Packet(buffer, start, length);
    }

    /// <summary>Its bytes: from the header of the layer it's at to the end of its payload.</summary>
    public Span<byte> Bytes => _buffer.Span.Slice(_start, _length);

    /// <summary>Its bytes, as the adapter sees them.</summary>
    public ScatterGatherList ScatterGather => _buffer.Slice(_start, _length);

    public int Length => _length;

    /// <summary>Makes room for a header of count bytes in front; returns it (zeroed), as the packet's first bytes.</summary>
    public Span<byte> Prepend(int count)
    {
        if (count < 0 || count > _start)
            throw new InvalidOperationException($"no room for a {count}-byte header (there's {_start})");
        _start -= count;
        _length += count;
        var header = _buffer.Span.Slice(_start, count);
        header.Clear();
        return header;
    }

    /// <summary>Takes count bytes (a header that's been read) off the front.</summary>
    public void RemoveFront(int count)
    {
        if (count < 0 || count > _length)
            throw new ArgumentOutOfRangeException(nameof(count));
        _start += count;
        _length -= count;
    }

    /// <summary>Drops what's past the first length bytes.</summary>
    public void Truncate(int length)
    {
        if (length < 0 || length > _length)
            throw new ArgumentOutOfRangeException(nameof(length));
        _length = length;
    }

    /// <summary>A copy of its bytes.</summary>
    public byte[] ToArray() => Bytes.ToArray();
}

/// <summary>Reads and writes the big-endian ("network order") fields of headers.</summary>
internal static class NetworkOrder
{
    public static ushort ReadUInt16(ReadOnlySpan<byte> bytes, int offset) => (ushort)(bytes[offset] << 8 | bytes[offset + 1]);

    public static uint ReadUInt32(ReadOnlySpan<byte> bytes, int offset) =>
        (uint)bytes[offset] << 24 | (uint)bytes[offset + 1] << 16 | (uint)bytes[offset + 2] << 8 | bytes[offset + 3];

    public static void WriteUInt16(Span<byte> bytes, int offset, ushort value)
    {
        bytes[offset] = (byte)(value >> 8);
        bytes[offset + 1] = (byte)value;
    }

    public static void WriteUInt32(Span<byte> bytes, int offset, uint value)
    {
        bytes[offset] = (byte)(value >> 24);
        bytes[offset + 1] = (byte)(value >> 16);
        bytes[offset + 2] = (byte)(value >> 8);
        bytes[offset + 3] = (byte)value;
    }
}
