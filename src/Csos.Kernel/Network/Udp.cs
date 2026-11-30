using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Csos.Kernel.Tasks;

namespace Csos.Kernel.Network;

/// <summary>A datagram a UDP socket received: its payload, who sent it, and the interface it came in on.</summary>
internal readonly struct UdpDatagram(IPv4EndPoint remote, byte[] data, NetworkInterface netif)
{
    public IPv4EndPoint Remote { get; } = remote;
    public byte[] Data { get; } = data;
    public NetworkInterface Interface { get; } = netif;
}

/// <summary>
/// A UDP socket: bound to a port (one of its own, if it's given none), it sends datagrams to
/// whoever it likes and receives those sent to its port. One bound to an interface sends out
/// of that interface only (broadcasts too, even before it has an address: as DHCP does), and
/// receives only what comes in on it; several such sockets may share a port. Datagrams wait
/// for <see cref="ReceiveAsync"/> in a queue, and are dropped while it's full. Only the event
/// loop may use it.
/// </summary>
internal sealed class UdpSocket : IDisposable
{
    private const int QueueCapacity = 64;

    private readonly AsyncQueue<UdpDatagram> _received = new(QueueCapacity);

    /// <summary>Binds a socket to the port (0: one of its own); to only the interface, if one's given. Throws if the port's taken.</summary>
    public UdpSocket(ushort port = 0, NetworkInterface netif = null)
    {
        Interface = netif;
        Port = Udp.Bind(this, port);
    }

    public ushort Port { get; }

    /// <summary>The interface it's bound to; null if it's on all of them.</summary>
    public NetworkInterface Interface { get; }

    /// <summary>Datagrams that arrived while its queue was full.</summary>
    public ulong Dropped { get; private set; }

    public bool IsDisposed { get; private set; }

    /// <summary>Sends the data, as one datagram, to the remote end.</summary>
    public Task SendToAsync(IPv4EndPoint remote, byte[] data)
    {
        if (IsDisposed)
            throw new InvalidOperationException($"UDP socket {Port} is closed");
        var route = Interface != null ? IPv4.Route(Interface, remote.Address) : IPv4.Route(remote.Address);
        return Udp.SendAsync(route, Port, remote, data);
    }

    /// <summary>The next datagram: now if one's waiting, or when one comes; canceled when the token is.</summary>
    public Task<UdpDatagram> ReceiveAsync(CancellationToken cancellationToken = default) => _received.TakeAsync(cancellationToken);

    /// <summary>The next datagram, if one comes within the milliseconds: throws TimeoutException if none does.</summary>
    public async Task<UdpDatagram> ReceiveAsync(int timeoutMilliseconds)
    {
        using var timeout = new CancellationTokenSource();
        var receive = _received.TakeAsync(timeout.Token);
        var delay = Clock.Delay(timeoutMilliseconds, timeout.Token);
        await Task.WhenAny(receive, delay);
        timeout.Cancel();
        if (!receive.IsCompletedSuccessfully)
            throw new TimeoutException($"nothing arrived on UDP port {Port} in {timeoutMilliseconds} ms");
        return receive.Result;
    }

    /// <summary>Unbinds its port: it receives no more.</summary>
    public void Dispose()
    {
        if (IsDisposed)
            return;
        IsDisposed = true;
        Udp.Unbind(this);
    }

    internal void Deliver(in UdpDatagram datagram)
    {
        if (!_received.TryAdd(datagram))
            Dropped++;
    }
}

/// <summary>
/// UDP: datagrams to and from ports, each with a checksum over it and the IPv4 addresses it's
/// between (one that comes without one is taken as it is). What arrives goes to the socket
/// bound to its port (one bound to the interface it came in on, before one bound to all).
/// </summary>
internal static class Udp
{
    private const int HeaderLength = 8;

    /// <summary>Where the ports sockets are given when they ask for none come from: IANA's dynamic range.</summary>
    private const ushort FirstEphemeralPort = 49152;

    private static readonly Dictionary<ushort, List<UdpSocket>> s_sockets = new();
    private static ushort s_nextEphemeralPort = FirstEphemeralPort;

    /// <summary>Datagrams received and dropped: malformed, a bad checksum, or to a port no socket is bound to.</summary>
    public static ulong Dropped { get; private set; }

    internal static ushort Bind(UdpSocket socket, ushort port)
    {
        if (port == 0)
            port = AllocatePort();
        if (!s_sockets.TryGetValue(port, out var sockets))
            s_sockets[port] = sockets = new List<UdpSocket>();
        foreach (var other in sockets)
        {
            if (other.Interface == null || socket.Interface == null || other.Interface == socket.Interface)
                throw new InvalidOperationException($"UDP port {port} is taken");
        }
        sockets.Add(socket);
        return port;
    }

    internal static void Unbind(UdpSocket socket)
    {
        if (s_sockets.TryGetValue(socket.Port, out var sockets))
        {
            sockets.Remove(socket);
            if (sockets.Count == 0)
                s_sockets.Remove(socket.Port);
        }
    }

    private static ushort AllocatePort()
    {
        for (int tries = 0; tries <= ushort.MaxValue - FirstEphemeralPort; tries++)
        {
            ushort port = s_nextEphemeralPort;
            s_nextEphemeralPort = port == ushort.MaxValue ? FirstEphemeralPort : (ushort)(port + 1);
            if (!s_sockets.ContainsKey(port))
                return port;
        }
        throw new InvalidOperationException("every ephemeral UDP port is taken");
    }

    internal static Task SendAsync(IPv4Route route, ushort sourcePort, IPv4EndPoint remote, byte[] data)
    {
        int length = HeaderLength + data.Length;
        if (length > ushort.MaxValue)
            throw new ArgumentException($"{data.Length} bytes don't fit a UDP datagram");
        var packet = Packet.Create(length);
        var bytes = packet.Bytes;
        NetworkOrder.WriteUInt16(bytes, 0, sourcePort);
        NetworkOrder.WriteUInt16(bytes, 2, remote.Port);
        NetworkOrder.WriteUInt16(bytes, 4, (ushort)length);
        new ReadOnlySpan<byte>(data).CopyTo(bytes.Slice(HeaderLength));
        ushort checksum = Checksum(route.Source, remote.Address, bytes);
        // 0 says there's no checksum: one that comes out as 0 is sent as its other form, all ones.
        NetworkOrder.WriteUInt16(bytes, 6, checksum == 0 ? (ushort)0xFFFF : checksum);
        return IPv4.SendAsync(route, remote.Address, IPProtocol.Udp, packet);
    }

    /// <summary>A UDP datagram arrived.</summary>
    internal static void Receive(IPv4Header header, Packet packet)
    {
        var bytes = packet.Bytes;
        if (bytes.Length < HeaderLength)
        {
            Dropped++;
            return;
        }
        int length = NetworkOrder.ReadUInt16(bytes, 4);
        if (length < HeaderLength || length > bytes.Length)
        {
            Dropped++;
            return;
        }
        packet.Truncate(length);
        bytes = packet.Bytes;
        if (NetworkOrder.ReadUInt16(bytes, 6) != 0 && Checksum(header.Source, header.Destination, bytes) != 0)
        {
            Dropped++;
            return;
        }
        var socket = SocketFor(NetworkOrder.ReadUInt16(bytes, 2), header.Interface);
        if (socket == null)
        {
            Dropped++;
            return;
        }
        var remote = new IPv4EndPoint(header.Source, NetworkOrder.ReadUInt16(bytes, 0));
        socket.Deliver(new UdpDatagram(remote, bytes.Slice(HeaderLength).ToArray(), header.Interface));
    }

    private static UdpSocket SocketFor(ushort port, NetworkInterface netif)
    {
        if (!s_sockets.TryGetValue(port, out var sockets))
            return null;
        UdpSocket any = null;
        foreach (var socket in sockets)
        {
            if (socket.Interface == netif)
                return socket;
            if (socket.Interface == null)
                any = socket;
        }
        return any;
    }

    /// <summary>The checksum of a datagram (its checksum field included: one with the right checksum in it comes out 0), with the pseudo-header of its addresses.</summary>
    private static ushort Checksum(IPv4Address source, IPv4Address destination, ReadOnlySpan<byte> datagram)
    {
        uint sum = 0;
        sum = InternetChecksum.Add(sum, (ushort)(source.Value >> 16));
        sum = InternetChecksum.Add(sum, (ushort)source.Value);
        sum = InternetChecksum.Add(sum, (ushort)(destination.Value >> 16));
        sum = InternetChecksum.Add(sum, (ushort)destination.Value);
        sum = InternetChecksum.Add(sum, (ushort)IPProtocol.Udp);
        sum = InternetChecksum.Add(sum, (ushort)datagram.Length);
        return InternetChecksum.Finish(InternetChecksum.Add(sum, datagram));
    }
}
