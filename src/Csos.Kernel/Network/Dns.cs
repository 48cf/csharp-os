using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace Csos.Kernel.Network;

/// <summary>
/// A DNS stub resolver: asks the DNS servers the interfaces were configured with (by DHCP) for
/// a name's IPv4 addresses, over UDP, each server twice before the next, and takes the A
/// records of the first answer. Names that are already addresses ("10.0.2.2") are their own.
/// </summary>
internal static class Dns
{
    private const ushort Port = 53;
    private const ushort TypeA = 1, ClassInternet = 1;
    private const ushort FlagResponse = 0x8000, FlagRecursionDesired = 0x0100, ResponseCodeMask = 0x000F;
    private const ushort ResponseNameError = 3;
    private const int HeaderLength = 12;
    private const int TimeoutMilliseconds = 2000;

    private static ushort s_id = 0x5EED;

    /// <summary>The name's IPv4 addresses. Throws if there's no server to ask, none answers, or the name doesn't exist.</summary>
    public static async Task<IPv4Address[]> ResolveAsync(string name)
    {
        if (TryParse(name, out var literal))
            return [literal];
        var servers = new List<IPv4Address>();
        foreach (var netif in NetworkInterfaces.All)
        {
            if (netif.IPv4 == null)
                continue;
            foreach (var server in netif.IPv4.DnsServers)
            {
                if (!servers.Contains(server))
                    servers.Add(server);
            }
        }
        if (servers.Count == 0)
            throw new InvalidOperationException($"no DNS server to resolve {name} with");

        ushort id = s_id++;
        byte[] query = Query(name, id);
        using var socket = new UdpSocket();
        foreach (var server in servers)
        {
            for (int attempt = 0; attempt < 2; attempt++)
            {
                await socket.SendToAsync(new IPv4EndPoint(server, Port), query);
                try
                {
                    while (true)
                    {
                        var reply = await socket.ReceiveAsync(TimeoutMilliseconds);
                        if (reply.Remote == new IPv4EndPoint(server, Port) && reply.Data.Length >= HeaderLength &&
                            NetworkOrder.ReadUInt16(reply.Data, 0) == id)
                            return Answer(name, reply.Data);
                    }
                }
                catch (TimeoutException)
                {
                }
            }
        }
        throw new TimeoutException($"no DNS server answered for {name}");
    }

    /// <summary>A dotted quad: "10.0.2.2".</summary>
    public static bool TryParse(string text, out IPv4Address address)
    {
        address = default;
        uint value = 0;
        int parts = 0, part = -1;
        for (int i = 0; i <= text.Length; i++)
        {
            if (i == text.Length || text[i] == '.')
            {
                if (part < 0 || ++parts > 4)
                    return false;
                value = value << 8 | (uint)part;
                part = -1;
            }
            else if (text[i] >= '0' && text[i] <= '9')
            {
                part = (part < 0 ? 0 : part * 10) + (text[i] - '0');
                if (part > 255)
                    return false;
            }
            else
            {
                return false;
            }
        }
        if (parts != 4)
            return false;
        address = new IPv4Address(value);
        return true;
    }

    /// <summary>A query for the name's A records, recursion desired.</summary>
    private static byte[] Query(string name, ushort id)
    {
        // A name may end with the root's empty label: "example.com.".
        string labels = name.EndsWith('.') ? name.Substring(0, name.Length - 1) : name;
        var bytes = new List<byte>();
        for (int i = 0; i < HeaderLength; i++)
            bytes.Add(0);
        foreach (string label in labels.Split('.'))
        {
            if (label.Length == 0 || label.Length > 63)
                throw new ArgumentException($"\"{name}\" isn't a domain name");
            bytes.Add((byte)label.Length);
            for (int i = 0; i < label.Length; i++)
                bytes.Add((byte)label[i]);
        }
        bytes.Add(0);
        bytes.Add(0);
        bytes.Add((byte)TypeA);
        bytes.Add(0);
        bytes.Add((byte)ClassInternet);
        var query = bytes.ToArray();
        NetworkOrder.WriteUInt16(query, 0, id);
        NetworkOrder.WriteUInt16(query, 2, FlagRecursionDesired);
        NetworkOrder.WriteUInt16(query, 4, 1); // one question
        return query;
    }

    /// <summary>The A records in a response's answers (following CNAMEs is the server's business: it lists their A records too).</summary>
    private static IPv4Address[] Answer(string name, byte[] message)
    {
        ushort flags = NetworkOrder.ReadUInt16(message, 2);
        if ((flags & FlagResponse) == 0)
            throw new InvalidOperationException("the DNS server sent a query, not a response");
        int code = flags & ResponseCodeMask;
        if (code == ResponseNameError)
            throw new InvalidOperationException($"{name} doesn't exist");
        if (code != 0)
            throw new InvalidOperationException($"the DNS server failed to resolve {name} (response code {code})");
        int questions = NetworkOrder.ReadUInt16(message, 4), answers = NetworkOrder.ReadUInt16(message, 6);
        int at = HeaderLength;
        for (int i = 0; i < questions; i++)
            at = SkipName(message, at) + 4;
        var addresses = new List<IPv4Address>();
        for (int i = 0; i < answers; i++)
        {
            at = SkipName(message, at);
            if (at + 10 > message.Length)
                break;
            ushort type = NetworkOrder.ReadUInt16(message, at), @class = NetworkOrder.ReadUInt16(message, at + 2);
            int length = NetworkOrder.ReadUInt16(message, at + 8);
            at += 10;
            if (at + length > message.Length)
                break;
            if (type == TypeA && @class == ClassInternet && length == 4)
                addresses.Add(IPv4Address.Read(message, at));
            at += length;
        }
        if (addresses.Count == 0)
            throw new InvalidOperationException($"{name} has no IPv4 address");
        return addresses.ToArray();
    }

    /// <summary>Where what follows a name starts: past its labels, up to its end or a pointer to the rest of it.</summary>
    private static int SkipName(byte[] message, int at)
    {
        while (at < message.Length)
        {
            byte length = message[at];
            if (length == 0)
                return at + 1;
            if ((length & 0xC0) == 0xC0)
                return at + 2;
            at += 1 + length;
        }
        throw new InvalidOperationException("a DNS response with a name cut short");
    }
}
