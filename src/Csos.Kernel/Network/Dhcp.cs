using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Csos.Kernel.Tasks;

namespace Csos.Kernel.Network;

/// <summary>
/// A DHCP client for one interface, which gets it an address, and keeps it: it broadcasts a
/// DISCOVER, REQUESTs the first OFFER, and configures the interface with what the ACK says
/// (its address, subnet, router and DNS servers). Halfway through the lease it renews it with
/// the server that gave it; from seven eighths on, with any server; and if the lease runs out,
/// the interface loses its address and it starts over. It runs as long as the interface is
/// there.
/// </summary>
internal sealed class DhcpClient
{
    private const ushort ServerPort = 67, ClientPort = 68;

    // BOOTP's fields, then DHCP's options after the magic cookie.
    private const byte BootRequest = 1, BootReply = 2;
    private const int FixedLength = 236, OptionsOffset = FixedLength + 4;
    private const uint MagicCookie = 0x63825363;
    /// <summary>The shortest BOOTP message: some servers drop shorter ones.</summary>
    private const int MinMessageLength = 300;

    // Options.
    private const byte OptionPad = 0, OptionSubnetMask = 1, OptionRouter = 3, OptionDnsServers = 6, OptionHostName = 12,
        OptionRequestedAddress = 50, OptionLeaseTime = 51, OptionMessageType = 53, OptionServerId = 54,
        OptionParameterRequestList = 55, OptionEnd = 255;

    // Message types.
    private const byte Discover = 1, Offer = 2, Request = 3, Ack = 5, Nak = 6;

    private const string HostName = "csos";

    private readonly NetworkInterface _netif;
    private uint _transaction;

    private DhcpClient(NetworkInterface netif) => _netif = netif;

    /// <summary>Starts configuring the interface, in the background, for as long as it's there.</summary>
    public static void Start(NetworkInterface netif) => _ = new DhcpClient(netif).RunAsync();

    /// <summary>What a server's OFFER or ACK says.</summary>
    private sealed class Lease
    {
        public byte Type;
        public IPv4Address Address, Server, SubnetMask, Router;
        public IPv4Address[] DnsServers = [];
        /// <summary>Seconds; uint.MaxValue is forever.</summary>
        public uint Duration = uint.MaxValue;
    }

    private async Task RunAsync()
    {
        using var socket = new UdpSocket(ClientPort, _netif);
        int failures = 0;
        while (_netif.Parent != null)
        {
            try
            {
                var lease = await AcquireAsync(socket);
                failures = 0;
                await KeepAsync(socket, lease);
            }
            catch (Exception e)
            {
                // Said once, not every time it's tried again.
                if (failures++ == 0)
                    Log.WriteLine($"csos: {_netif.Name}: dhcp: {e.Message}; trying again");
                await Clock.Delay(failures < 6 ? 1000 << failures : 60_000);
            }
        }
    }

    /// <summary>DISCOVER, OFFER, REQUEST, ACK: a lease, which the interface is then configured with.</summary>
    private async Task<Lease> AcquireAsync(UdpSocket socket)
    {
        NewTransaction();
        Lease offer = null;
        for (int attempt = 0; offer == null; attempt++)
        {
            if (attempt == 4)
                throw new TimeoutException("no server answered its DISCOVER");
            await SendAsync(socket, Discover, IPv4Address.Broadcast, IPv4Address.Any, null);
            offer = await ReceiveAsync(socket, 2000 << attempt, Offer);
        }

        for (int attempt = 0; attempt < 4; attempt++)
        {
            await SendAsync(socket, Request, IPv4Address.Broadcast, IPv4Address.Any, offer);
            var reply = await ReceiveAsync(socket, 2000 << attempt, Ack, Nak);
            if (reply == null)
                continue;
            if (reply.Type == Nak)
                throw new InvalidOperationException($"{offer.Server} took back its offer of {offer.Address}");
            Configure(reply);
            return reply;
        }
        throw new TimeoutException($"{offer.Server} didn't answer the REQUEST for {offer.Address}");
    }

    /// <summary>Renews the lease, from halfway through it, until it can't; returns once it's lost.</summary>
    private async Task KeepAsync(UdpSocket socket, Lease lease)
    {
        while (lease.Duration != uint.MaxValue)
        {
            ulong start = Clock.Milliseconds;
            ulong duration = lease.Duration * 1000UL;
            ulong renewAt = start + duration / 2, rebindAt = start + duration / 8 * 7, expiresAt = start + duration;
            await DelayUntil(renewAt);

            Lease renewed = null;
            while (renewed == null && Clock.Milliseconds < expiresAt)
            {
                // To the server that gave it until seven eighths of the way through; then to any.
                bool rebinding = Clock.Milliseconds >= rebindAt;
                NewTransaction();
                try
                {
                    await SendAsync(socket, Request, rebinding ? IPv4Address.Broadcast : lease.Server, lease.Address, null);
                    var reply = await ReceiveAsync(socket, 4000, Ack, Nak);
                    if (reply?.Type == Nak)
                        break;
                    renewed = reply;
                }
                catch (Exception e)
                {
                    Log.WriteLine($"csos: {_netif.Name}: dhcp: couldn't renew: {e.Message}");
                }
                if (renewed == null)
                {
                    // Again halfway to the next deadline, but not more often than every 10 seconds.
                    ulong now = Clock.Milliseconds;
                    ulong remaining = (now < rebindAt ? rebindAt : expiresAt) - now;
                    ulong wait = remaining / 2 > 10_000 ? remaining / 2 : remaining < 10_000 ? remaining : 10_000;
                    await DelayUntil(now + wait);
                }
            }
            if (renewed == null)
            {
                Log.WriteLine($"csos: {_netif.Name}: dhcp: lost the lease on {lease.Address}");
                _netif.IPv4 = null;
                return;
            }
            if (renewed.Address != lease.Address || renewed.Router != lease.Router || renewed.SubnetMask != lease.SubnetMask)
                Configure(renewed);
            lease = renewed;
        }
        // Forever: there's nothing more to do while the interface is there.
        await new TaskCompletionSource().Task;
    }

    private static Task DelayUntil(ulong milliseconds)
    {
        ulong now = Clock.Milliseconds;
        if (milliseconds <= now)
            return Task.CompletedTask;
        ulong wait = milliseconds - now;
        return Clock.Delay(wait > int.MaxValue ? int.MaxValue : (int)wait);
    }

    private void Configure(Lease lease)
    {
        int prefixLength = lease.SubnetMask.IsAny ? DefaultPrefixLength(lease.Address) : IPv4Configuration.PrefixLengthOf(lease.SubnetMask);
        _netif.IPv4 = new IPv4Configuration(lease.Address, prefixLength, lease.Router, lease.DnsServers);
        string duration = lease.Duration == uint.MaxValue ? "forever" : $"for {lease.Duration} s";
        Log.WriteLine($"csos: {_netif.Name}: dhcp: leased {lease.Address} from {lease.Server}, {duration}");
    }

    /// <summary>A class's prefix length, for a server that doesn't say the subnet mask.</summary>
    private static int DefaultPrefixLength(IPv4Address address) => (address.Value >> 24) switch
    {
        < 128 => 8,
        < 192 => 16,
        _ => 24,
    };

    private void NewTransaction() =>
        _transaction = (uint)(Clock.Ticks * 2654435761UL) ^ (uint)_netif.MacAddress.GetHashCode() ^ _transaction << 7;

    /// <summary>
    /// Sends a message: to the destination (a broadcast, or the server, to renew). A REQUEST
    /// for an offer names its address and server; one to renew a lease has the address it's
    /// leased in ciaddr instead.
    /// </summary>
    private Task SendAsync(UdpSocket socket, byte type, IPv4Address destination, IPv4Address clientAddress, Lease offer)
    {
        var message = new byte[MinMessageLength];
        message[0] = BootRequest;
        message[1] = 1; // Ethernet
        message[2] = 6;
        NetworkOrder.WriteUInt32(message, 4, _transaction);
        // Broadcast the replies while there's no address to send them to.
        if (clientAddress.IsAny)
            NetworkOrder.WriteUInt16(message, 10, 0x8000);
        clientAddress.Write(message, 12);
        _netif.MacAddress.Write(message, 28);
        NetworkOrder.WriteUInt32(message, FixedLength, MagicCookie);

        int at = OptionsOffset;
        message[at++] = OptionMessageType;
        message[at++] = 1;
        message[at++] = type;
        if (offer != null)
        {
            at = PutAddress(message, at, OptionRequestedAddress, offer.Address);
            at = PutAddress(message, at, OptionServerId, offer.Server);
        }
        message[at++] = OptionHostName;
        message[at++] = (byte)HostName.Length;
        for (int i = 0; i < HostName.Length; i++)
            message[at++] = (byte)HostName[i];
        message[at++] = OptionParameterRequestList;
        message[at++] = 4;
        message[at++] = OptionSubnetMask;
        message[at++] = OptionRouter;
        message[at++] = OptionDnsServers;
        message[at++] = OptionLeaseTime;
        message[at] = OptionEnd;
        return socket.SendToAsync(new IPv4EndPoint(destination, ServerPort), message);
    }

    private static int PutAddress(byte[] message, int at, byte option, IPv4Address address)
    {
        message[at] = option;
        message[at + 1] = 4;
        address.Write(message, at + 2);
        return at + 6;
    }

    /// <summary>The first reply to this transaction of one of the types, within the milliseconds; null if none comes.</summary>
    private async Task<Lease> ReceiveAsync(UdpSocket socket, int timeoutMilliseconds, byte type, byte otherType = 0)
    {
        ulong deadline = Clock.Milliseconds + (ulong)timeoutMilliseconds;
        while (true)
        {
            ulong now = Clock.Milliseconds;
            if (now >= deadline)
                return null;
            UdpDatagram datagram;
            try
            {
                datagram = await socket.ReceiveAsync((int)(deadline - now));
            }
            catch (TimeoutException)
            {
                return null;
            }
            var lease = Parse(datagram.Data);
            // A server should say who it is; if it doesn't, it's who sent the reply.
            if (lease != null && lease.Server.IsAny)
                lease.Server = datagram.Remote.Address;
            if (lease != null && (lease.Type == type || (otherType != 0 && lease.Type == otherType)))
                return lease;
        }
    }

    /// <summary>A reply to this transaction, for this interface; null if it's not one, or it's malformed.</summary>
    private Lease Parse(byte[] message)
    {
        if (message.Length < OptionsOffset || message[0] != BootReply || NetworkOrder.ReadUInt32(message, 4) != _transaction ||
            MacAddress.Read(message, 28) != _netif.MacAddress || NetworkOrder.ReadUInt32(message, FixedLength) != MagicCookie)
            return null;
        var lease = new Lease { Address = IPv4Address.Read(message, 16) };
        int at = OptionsOffset;
        while (at < message.Length && message[at] != OptionEnd)
        {
            byte option = message[at];
            if (option == OptionPad)
            {
                at++;
                continue;
            }
            if (at + 2 > message.Length || at + 2 + message[at + 1] > message.Length)
                return null;
            int length = message[at + 1], value = at + 2;
            switch (option)
            {
                case OptionMessageType when length == 1:
                    lease.Type = message[value];
                    break;
                case OptionServerId when length == 4:
                    lease.Server = IPv4Address.Read(message, value);
                    break;
                case OptionSubnetMask when length == 4:
                    lease.SubnetMask = IPv4Address.Read(message, value);
                    break;
                case OptionRouter when length >= 4:
                    lease.Router = IPv4Address.Read(message, value);
                    break;
                case OptionLeaseTime when length == 4:
                    lease.Duration = NetworkOrder.ReadUInt32(message, value);
                    break;
                case OptionDnsServers when length >= 4:
                    var servers = new List<IPv4Address>();
                    for (int i = 0; i + 4 <= length; i += 4)
                        servers.Add(IPv4Address.Read(message, value + i));
                    lease.DnsServers = servers.ToArray();
                    break;
            }
            at = value + length;
        }
        return lease.Type != 0 ? lease : null;
    }
}
