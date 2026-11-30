using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Csos.Kernel.Tasks;

namespace Csos.Kernel.Network;

/// <summary>
/// ICMP's echo: requests to this host are answered, and <see cref="PingAsync"/> sends requests
/// of its own, matched to their replies by identifier and sequence number.
/// </summary>
internal static class Icmp
{
    private const byte EchoReply = 0, EchoRequest = 8;
    private const int HeaderLength = 8;

    /// <summary>The identifier of this host's echo requests.</summary>
    private const ushort Identifier = 0xC505;

    private static ushort s_sequence;
    // The pings waiting for their reply, by sequence number.
    private static readonly Dictionary<ushort, TaskCompletionSource> s_pings = new();

    /// <summary>Sends the destination an echo request; returns the milliseconds its reply took. Throws TimeoutException if none comes in time.</summary>
    public static async Task<ulong> PingAsync(IPv4Address destination, int timeoutMilliseconds = 1000, int dataLength = 32)
    {
        ushort sequence = s_sequence++;
        var packet = Packet.Create(HeaderLength + dataLength);
        var bytes = packet.Bytes;
        bytes[0] = EchoRequest;
        NetworkOrder.WriteUInt16(bytes, 4, Identifier);
        NetworkOrder.WriteUInt16(bytes, 6, sequence);
        for (int i = 0; i < dataLength; i++)
            bytes[HeaderLength + i] = (byte)('a' + i % 26);
        NetworkOrder.WriteUInt16(bytes, 2, InternetChecksum.Compute(bytes));

        var reply = new TaskCompletionSource();
        s_pings[sequence] = reply;
        try
        {
            ulong sent = Clock.Milliseconds;
            await IPv4.SendAsync(destination, IPProtocol.Icmp, packet);
            if (await Task.WhenAny(reply.Task, Clock.Delay(timeoutMilliseconds)) != reply.Task)
                throw new TimeoutException($"no echo reply from {destination} in {timeoutMilliseconds} ms");
            return Clock.Milliseconds - sent;
        }
        finally
        {
            s_pings.Remove(sequence);
        }
    }

    /// <summary>An ICMP message arrived.</summary>
    internal static void Receive(IPv4Header header, Packet packet)
    {
        var bytes = packet.Bytes;
        if (bytes.Length < HeaderLength || InternetChecksum.Compute(bytes) != 0)
            return;
        switch (bytes[0])
        {
            case EchoRequest when bytes[1] == 0 && header.Destination == header.Interface.IPv4?.Address:
                _ = ReplyAsync(header, packet);
                break;
            case EchoReply when NetworkOrder.ReadUInt16(bytes, 4) == Identifier:
                if (s_pings.TryGetValue(NetworkOrder.ReadUInt16(bytes, 6), out var reply))
                    reply.TrySetResult();
                break;
        }
    }

    /// <summary>Answers an echo request with the same identifier, sequence number and data.</summary>
    private static async Task ReplyAsync(IPv4Header request, Packet packet)
    {
        try
        {
            var reply = Packet.Create(packet.Bytes);
            var bytes = reply.Bytes;
            bytes[0] = EchoReply;
            NetworkOrder.WriteUInt16(bytes, 2, 0);
            NetworkOrder.WriteUInt16(bytes, 2, InternetChecksum.Compute(bytes));
            await IPv4.SendAsync(request.Source, IPProtocol.Icmp, reply);
        }
        catch (Exception e)
        {
            Log.WriteLine($"csos: icmp: couldn't answer {request.Source}'s echo request: {e.Message}");
        }
    }
}
