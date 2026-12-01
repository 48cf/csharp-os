using System;
using System.Threading.Tasks;
using Csos.Kernel.Tasks;

namespace Csos.Kernel.Network;

/// <summary>What an IPv4 datagram carries.</summary>
internal enum IPProtocol : byte
{
    Icmp = 1,
    Tcp = 6,
    Udp = 17,
}

/// <summary>A received datagram's header, as the protocol it carries is handed it: where it came in, from whom, to whom.</summary>
internal readonly struct IPv4Header(NetworkInterface netif, IPv4Address source, IPv4Address destination, IPProtocol protocol, byte timeToLive)
{
    public NetworkInterface Interface { get; } = netif;
    public IPv4Address Source { get; } = source;
    public IPv4Address Destination { get; } = destination;
    public IPProtocol Protocol { get; } = protocol;
    public byte TimeToLive { get; } = timeToLive;
}

/// <summary>Where a datagram goes out: the interface, the source address it's sent from, and the next hop on the link (the destination, or a router).</summary>
internal readonly struct IPv4Route(NetworkInterface netif, IPv4Address source, IPv4Address nextHop)
{
    public NetworkInterface Interface { get; } = netif;
    public IPv4Address Source { get; } = source;
    public IPv4Address NextHop { get; } = nextHop;
}

/// <summary>
/// IPv4: datagrams, routed out of the interface whose subnet has the destination, or else
/// to the first gateway; and those received, checked and handed to the protocol they carry.
/// Neither sent nor received datagrams are fragmented: what's bigger than the MTU isn't sent,
/// and fragments that arrive are dropped. A datagram to this host's own address is delivered
/// to it without going out.
/// </summary>
internal static class IPv4
{
    public const int HeaderLength = 20;
    private const byte DefaultTimeToLive = 64;
    private const ushort DontFragment = 0x4000, MoreFragments = 0x2000, FragmentOffsetMask = 0x1FFF;

    private static ushort s_identification;

    /// <summary>Datagrams received and dropped: malformed, fragmented, not for this host, or carrying a protocol nothing here speaks.</summary>
    public static ulong Dropped { get; private set; }

    /// <summary>The route to the destination: throws if there's none (no configured interface reaches it).</summary>
    public static IPv4Route Route(IPv4Address destination)
    {
        // An interface whose subnet has it first, then one with a gateway.
        foreach (var netif in NetworkInterfaces.All)
        {
            if (TryRoute(netif, destination, onLinkOnly: true, out var route))
                return route;
        }
        foreach (var netif in NetworkInterfaces.All)
        {
            if (TryRoute(netif, destination, onLinkOnly: false, out var route))
                return route;
        }
        throw new InvalidOperationException($"no route to {destination}");
    }

    /// <summary>
    /// The route to the destination out of the interface: directly if it's on its subnet (or a
    /// broadcast, which is all an interface without an address can send), else through its
    /// gateway. Throws if the interface can't reach it.
    /// </summary>
    public static IPv4Route Route(NetworkInterface netif, IPv4Address destination)
    {
        if (netif.IPv4 == null && destination.IsBroadcast)
            return new IPv4Route(netif, IPv4Address.Any, destination);
        if (TryRoute(netif, destination, onLinkOnly: false, out var route))
            return route;
        throw new InvalidOperationException($"no route to {destination} from {netif.Name}");
    }

    private static bool TryRoute(NetworkInterface netif, IPv4Address destination, bool onLinkOnly, out IPv4Route route)
    {
        var configuration = netif.IPv4;
        route = default;
        if (configuration == null)
            return false;
        if (destination.IsBroadcast || destination == configuration.Address || configuration.IsOnLink(destination))
            route = new IPv4Route(netif, configuration.Address, destination);
        else if (!onLinkOnly && !configuration.Gateway.IsAny)
            route = new IPv4Route(netif, configuration.Address, configuration.Gateway);
        else
            return false;
        return true;
    }

    /// <summary>Sends the payload to the destination, by the route there.</summary>
    public static Task SendAsync(IPv4Address destination, IPProtocol protocol, Packet payload) =>
        SendAsync(Route(destination), destination, protocol, payload);

    /// <summary>Prepends the header, and sends the datagram to the destination by the route given.</summary>
    public static async Task SendAsync(IPv4Route route, IPv4Address destination, IPProtocol protocol, Packet payload)
    {
        var netif = route.Interface;
        int length = HeaderLength + payload.Length;
        if (length > netif.Mtu)
            throw new ArgumentException($"a {length}-byte datagram, over {netif.Name}'s MTU of {netif.Mtu} (and it isn't fragmented)");
        var header = payload.Prepend(HeaderLength);
        header[0] = 0x45; // version 4, a 5-word header
        NetworkOrder.WriteUInt16(header, 2, (ushort)length);
        NetworkOrder.WriteUInt16(header, 4, s_identification++);
        NetworkOrder.WriteUInt16(header, 6, DontFragment);
        header[8] = DefaultTimeToLive;
        header[9] = (byte)protocol;
        route.Source.Write(header, 12);
        destination.Write(header, 16);
        NetworkOrder.WriteUInt16(header, 10, InternetChecksum.Compute(header));

        var configuration = netif.IPv4;
        if (configuration != null && route.NextHop == configuration.Address)
        {
            // To this host: received on the next turn of the event loop, as if it had come back in.
            EventLoop.Current.Post(() => Receive(netif, payload));
            return;
        }
        await Ethernet.SendAsync(netif, await MacAddressOf(netif, route.NextHop), EtherType.IPv4, payload);
    }

    /// <summary>The MAC address a datagram to the next hop is sent to: broadcast for a broadcast, a multicast group's, or the host's own, by ARP.</summary>
    private static Task<MacAddress> MacAddressOf(NetworkInterface netif, IPv4Address nextHop)
    {
        var configuration = netif.IPv4;
        if (nextHop.IsBroadcast || (configuration != null && nextHop == configuration.SubnetBroadcast))
            return Task.FromResult(MacAddress.Broadcast);
        if (nextHop.IsMulticast)
        {
            // 01:00:5e, then the group's low 23 bits.
            uint group = nextHop.Value & 0x7F_FFFF;
            return Task.FromResult(MacAddress.FromBytes([0x01, 0x00, 0x5E, (byte)(group >> 16), (byte)(group >> 8), (byte)group]));
        }
        return netif.Arp.ResolveAsync(nextHop);
    }

    /// <summary>An IPv4 datagram arrived on the interface.</summary>
    internal static void Receive(NetworkInterface netif, Packet packet)
    {
        var bytes = packet.Bytes;
        if (bytes.Length < HeaderLength || bytes[0] >> 4 != 4)
        {
            Dropped++;
            return;
        }
        int headerLength = (bytes[0] & 0xF) * 4;
        int totalLength = NetworkOrder.ReadUInt16(bytes, 2);
        if (headerLength < HeaderLength || totalLength < headerLength || totalLength > bytes.Length ||
            InternetChecksum.Compute(bytes.Slice(0, headerLength)) != 0)
        {
            Dropped++;
            return;
        }
        ushort fragment = NetworkOrder.ReadUInt16(bytes, 6);
        if ((fragment & (MoreFragments | FragmentOffsetMask)) != 0)
        {
            Dropped++;
            return;
        }
        var source = IPv4Address.Read(bytes, 12);
        var destination = IPv4Address.Read(bytes, 16);
        if (!IsForUs(netif, destination))
        {
            Dropped++;
            return;
        }
        var header = new IPv4Header(netif, source, destination, (IPProtocol)bytes[9], bytes[8]);
        packet.Truncate(totalLength);
        packet.RemoveFront(headerLength);
        switch (header.Protocol)
        {
            case IPProtocol.Icmp:
                Icmp.Receive(header, packet);
                break;
            case IPProtocol.Udp:
                Udp.Receive(header, packet);
                break;
            default:
                Dropped++;
                break;
        }
    }

    /// <summary>
    /// Whether a datagram to the destination is this host's to take: one to its address, or a
    /// broadcast; or, while the interface has no address yet, any (a DHCP server may send its
    /// offer to the address it offers).
    /// </summary>
    private static bool IsForUs(NetworkInterface netif, IPv4Address destination)
    {
        var configuration = netif.IPv4;
        if (destination.IsBroadcast)
            return true;
        if (configuration == null)
            return !destination.IsMulticast;
        return destination == configuration.Address || destination == configuration.SubnetBroadcast;
    }
}
