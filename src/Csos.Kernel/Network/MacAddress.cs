using System;

namespace Csos.Kernel.Network;

/// <summary>An Ethernet (MAC) address: 48 bits, written "52:54:00:12:34:56".</summary>
internal readonly struct MacAddress : IEquatable<MacAddress>
{
    // The six bytes, the first in the most significant of the low 48 bits.
    private readonly ulong _value;

    private MacAddress(ulong value) => _value = value & 0xFFFF_FFFF_FFFF;

    /// <summary>ff:ff:ff:ff:ff:ff: every station on the link.</summary>
    public static MacAddress Broadcast => new MacAddress(ulong.MaxValue);

    public static MacAddress None => default;

    /// <summary>Whether it's for a group of stations (multicast, broadcast included), not one.</summary>
    public bool IsGroup => (_value >> 40 & 1) != 0;

    public bool IsBroadcast => _value == 0xFFFF_FFFF_FFFF;

    /// <summary>The address in the six bytes from the offset.</summary>
    public static MacAddress Read(ReadOnlySpan<byte> bytes, int offset)
    {
        ulong value = 0;
        for (int i = 0; i < 6; i++)
            value = value << 8 | bytes[offset + i];
        return new MacAddress(value);
    }

    /// <summary>The address from six bytes.</summary>
    public static MacAddress FromBytes(byte[] bytes) => Read(bytes, 0);

    /// <summary>Writes its six bytes from the offset.</summary>
    public void Write(Span<byte> bytes, int offset)
    {
        for (int i = 0; i < 6; i++)
            bytes[offset + i] = (byte)(_value >> (40 - 8 * i));
    }

    public bool Equals(MacAddress other) => _value == other._value;
    public override bool Equals(object obj) => obj is MacAddress other && Equals(other);
    public override int GetHashCode() => (int)_value ^ (int)(_value >> 32);
    public static bool operator ==(MacAddress left, MacAddress right) => left._value == right._value;
    public static bool operator !=(MacAddress left, MacAddress right) => left._value != right._value;

    public override string ToString()
    {
        var parts = new string[6];
        for (int i = 0; i < 6; i++)
            parts[i] = ((byte)(_value >> (40 - 8 * i))).ToString("x2");
        return string.Join(":", parts);
    }
}
