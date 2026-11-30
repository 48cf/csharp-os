using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Csos.Kernel.Tasks;

namespace Csos.Kernel.Network;

/// <summary>
/// An interface's ARP: the MAC addresses of hosts on its link by their IPv4 addresses, learned
/// from their requests and replies; the requests that resolve the addresses that aren't known
/// yet; and the replies to those asking for the interface's own address.
/// </summary>
internal sealed class Arp(NetworkInterface netif)
{
    private const ushort HardwareEthernet = 1;
    private const ushort OperationRequest = 1, OperationReply = 2;
    private const int PacketLength = 28;

    /// <summary>How long an address learned is believed.</summary>
    private const ulong EntryLifetime = 300_000; // milliseconds

    /// <summary>How many requests a resolution sends, a second apart, before giving up.</summary>
    private const int Attempts = 3;

    private readonly Dictionary<IPv4Address, (MacAddress Mac, ulong Expires)> _entries = new();
    // The resolutions waiting for a reply.
    private readonly Dictionary<IPv4Address, TaskCompletionSource<MacAddress>> _pending = new();

    /// <summary>The MAC address of the host on the link with the address: known, or asked for (throws if no one answers).</summary>
    public Task<MacAddress> ResolveAsync(IPv4Address address)
    {
        if (_entries.TryGetValue(address, out var entry) && entry.Expires > Clock.Milliseconds)
            return Task.FromResult(entry.Mac);
        if (_pending.TryGetValue(address, out var pending))
            return pending.Task;
        var resolution = new TaskCompletionSource<MacAddress>();
        _pending[address] = resolution;
        _ = RequestAsync(address, resolution);
        return resolution.Task;
    }

    private async Task RequestAsync(IPv4Address address, TaskCompletionSource<MacAddress> resolution)
    {
        try
        {
            for (int attempt = 0; attempt < Attempts && !resolution.Task.IsCompleted; attempt++)
            {
                await SendAsync(OperationRequest, MacAddress.Broadcast, MacAddress.None, address);
                await Task.WhenAny(resolution.Task, Clock.Delay(1000));
            }
        }
        catch (Exception e)
        {
            resolution.TrySetException(e);
        }
        if (_pending.TryGetValue(address, out var pending) && pending == resolution)
            _pending.Remove(address);
        resolution.TrySetException(new TimeoutException($"{netif.Name}: no ARP reply from {address}"));
    }

    /// <summary>An ARP packet arrived.</summary>
    internal void Receive(Packet packet)
    {
        var bytes = packet.Bytes;
        if (bytes.Length < PacketLength || NetworkOrder.ReadUInt16(bytes, 0) != HardwareEthernet ||
            NetworkOrder.ReadUInt16(bytes, 2) != (ushort)EtherType.IPv4 || bytes[4] != 6 || bytes[5] != 4)
        {
            netif.CountUnhandled();
            return;
        }
        ushort operation = NetworkOrder.ReadUInt16(bytes, 6);
        var senderMac = MacAddress.Read(bytes, 8);
        var senderAddress = IPv4Address.Read(bytes, 14);
        var targetAddress = IPv4Address.Read(bytes, 24);
        var configuration = netif.IPv4;
        bool forUs = configuration != null && targetAddress == configuration.Address;

        // What a host says of itself is learned if it's asking for this host (it'll be answered),
        // or already known (it may have changed), or being resolved.
        if (!senderAddress.IsAny && (forUs || _entries.ContainsKey(senderAddress) || _pending.ContainsKey(senderAddress)))
        {
            _entries[senderAddress] = (senderMac, Clock.Milliseconds + EntryLifetime);
            if (_pending.TryGetValue(senderAddress, out var resolution))
            {
                _pending.Remove(senderAddress);
                resolution.TrySetResult(senderMac);
            }
        }
        if (forUs && operation == OperationRequest)
            _ = ReplyAsync(senderMac, senderAddress);
    }

    private async Task ReplyAsync(MacAddress mac, IPv4Address address)
    {
        try
        {
            await SendAsync(OperationReply, mac, mac, address);
        }
        catch (Exception e)
        {
            Log.WriteLine($"csos: {netif.Name}: couldn't send an ARP reply to {address}: {e.Message}");
        }
    }

    private Task SendAsync(ushort operation, MacAddress destination, MacAddress targetMac, IPv4Address targetAddress)
    {
        var packet = Packet.Create(PacketLength);
        var bytes = packet.Bytes;
        NetworkOrder.WriteUInt16(bytes, 0, HardwareEthernet);
        NetworkOrder.WriteUInt16(bytes, 2, (ushort)EtherType.IPv4);
        bytes[4] = 6;
        bytes[5] = 4;
        NetworkOrder.WriteUInt16(bytes, 6, operation);
        netif.MacAddress.Write(bytes, 8);
        (netif.IPv4?.Address ?? IPv4Address.Any).Write(bytes, 14);
        targetMac.Write(bytes, 18);
        targetAddress.Write(bytes, 24);
        return Ethernet.SendAsync(netif, destination, EtherType.Arp, packet);
    }
}
