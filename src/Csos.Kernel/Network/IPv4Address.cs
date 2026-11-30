using System;

namespace Csos.Kernel.Network;

/// <summary>An IPv4 address: 32 bits, written "10.0.2.15".</summary>
internal readonly struct IPv4Address : IEquatable<IPv4Address>
{
    public IPv4Address(uint value) => Value = value;

    public IPv4Address(byte a, byte b, byte c, byte d) => Value = (uint)a << 24 | (uint)b << 16 | (uint)c << 8 | d;

    /// <summary>The address as a number: its first byte the most significant.</summary>
    public uint Value { get; }

    /// <summary>0.0.0.0: no address (yet), as a source; any of this host's, as a socket's.</summary>
    public static IPv4Address Any => default;

    /// <summary>255.255.255.255: every host on the link.</summary>
    public static IPv4Address Broadcast => new IPv4Address(uint.MaxValue);

    public bool IsAny => Value == 0;
    public bool IsBroadcast => Value == uint.MaxValue;

    /// <summary>Whether it's a multicast group's (224.0.0.0/4).</summary>
    public bool IsMulticast => Value >> 28 == 0xE;

    public static IPv4Address Read(ReadOnlySpan<byte> bytes, int offset) => new IPv4Address(NetworkOrder.ReadUInt32(bytes, offset));

    public void Write(Span<byte> bytes, int offset) => NetworkOrder.WriteUInt32(bytes, offset, Value);

    /// <summary>The mask of a prefix length: /24 is 255.255.255.0.</summary>
    public static IPv4Address MaskOf(int prefixLength) =>
        prefixLength <= 0 ? Any : prefixLength >= 32 ? Broadcast : new IPv4Address(uint.MaxValue << (32 - prefixLength));

    public bool Equals(IPv4Address other) => Value == other.Value;
    public override bool Equals(object obj) => obj is IPv4Address other && Equals(other);
    public override int GetHashCode() => (int)Value;
    public static bool operator ==(IPv4Address left, IPv4Address right) => left.Value == right.Value;
    public static bool operator !=(IPv4Address left, IPv4Address right) => left.Value != right.Value;

    public override string ToString() => $"{Value >> 24}.{Value >> 16 & 0xFF}.{Value >> 8 & 0xFF}.{Value & 0xFF}";
}

/// <summary>An IPv4 address and a port: one end of a UDP or TCP conversation.</summary>
internal readonly struct IPv4EndPoint(IPv4Address address, ushort port) : IEquatable<IPv4EndPoint>
{
    public IPv4Address Address { get; } = address;
    public ushort Port { get; } = port;

    public bool Equals(IPv4EndPoint other) => Address == other.Address && Port == other.Port;
    public override bool Equals(object obj) => obj is IPv4EndPoint other && Equals(other);
    public override int GetHashCode() => (int)Address.Value ^ Port << 16;
    public static bool operator ==(IPv4EndPoint left, IPv4EndPoint right) => left.Equals(right);
    public static bool operator !=(IPv4EndPoint left, IPv4EndPoint right) => !left.Equals(right);

    public override string ToString() => $"{Address}:{Port}";
}

/// <summary>An interface's IPv4 configuration: its address on its subnet, the router beyond it (if there's one), and the DNS servers to ask.</summary>
internal sealed class IPv4Configuration(IPv4Address address, int prefixLength, IPv4Address gateway, IPv4Address[] dnsServers)
{
    public IPv4Address Address { get; } = address;

    /// <summary>How many of the address's leading bits are its subnet's: 24 for a 255.255.255.0 mask.</summary>
    public int PrefixLength { get; } = prefixLength;

    public IPv4Address SubnetMask => IPv4Address.MaskOf(PrefixLength);

    /// <summary>The router to send what's off the subnet to; Any if there's none.</summary>
    public IPv4Address Gateway { get; } = gateway;

    public IPv4Address[] DnsServers { get; } = dnsServers ?? [];

    /// <summary>The address every host on the subnet receives.</summary>
    public IPv4Address SubnetBroadcast => new IPv4Address(Address.Value | ~SubnetMask.Value);

    /// <summary>Whether the address is on the subnet, so it's sent to directly rather than through the gateway.</summary>
    public bool IsOnLink(IPv4Address address) => (address.Value & SubnetMask.Value) == (Address.Value & SubnetMask.Value);

    /// <summary>The prefix length of a subnet mask (its leading ones).</summary>
    public static int PrefixLengthOf(IPv4Address mask)
    {
        int length = 0;
        while (length < 32 && (mask.Value & (1u << (31 - length))) != 0)
            length++;
        return length;
    }

    public override string ToString()
    {
        string text = $"{Address}/{PrefixLength}";
        if (!Gateway.IsAny)
            text += $" via {Gateway}";
        if (DnsServers.Length > 0)
        {
            var servers = new string[DnsServers.Length];
            for (int i = 0; i < servers.Length; i++)
                servers[i] = DnsServers[i].ToString();
            text += $", DNS {string.Join(", ", servers)}";
        }
        return text;
    }
}
