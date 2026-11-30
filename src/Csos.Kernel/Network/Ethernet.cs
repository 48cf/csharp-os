using System;
using System.Threading.Tasks;

namespace Csos.Kernel.Network;

/// <summary>What an Ethernet frame carries.</summary>
internal enum EtherType : ushort
{
    IPv4 = 0x0800,
    Arp = 0x0806,
    IPv6 = 0x86DD,
}

/// <summary>
/// Ethernet II framing: the destination's and source's MAC addresses and the EtherType, then
/// the payload (46 bytes at least: shorter ones are padded, which the layer above trims by
/// its own length). Frames are handed up by their EtherType; the frame check sequence is the
/// adapter's business.
/// </summary>
internal static class Ethernet
{
    public const int HeaderLength = 14;

    /// <summary>The shortest frame, without its frame check sequence.</summary>
    public const int MinFrameLength = 60;

    /// <summary>Prepends the header for the interface to send the payload to the destination.</summary>
    public static Task SendAsync(NetworkInterface netif, MacAddress destination, EtherType type, Packet payload)
    {
        var header = payload.Prepend(HeaderLength);
        destination.Write(header, 0);
        netif.MacAddress.Write(header, 6);
        NetworkOrder.WriteUInt16(header, 12, (ushort)type);
        return netif.TransmitFrameAsync(payload);
    }

    /// <summary>A frame the interface received: handed up, if it's for this station and something here speaks its EtherType.</summary>
    internal static void Receive(NetworkInterface netif, Packet frame)
    {
        var bytes = frame.Bytes;
        if (bytes.Length < HeaderLength)
            return;
        var destination = MacAddress.Read(bytes, 0);
        if (destination != netif.MacAddress && !destination.IsBroadcast)
            return;
        var type = (EtherType)NetworkOrder.ReadUInt16(bytes, 12);
        frame.RemoveFront(HeaderLength);
        switch (type)
        {
            case EtherType.Arp:
                netif.Arp.Receive(frame);
                break;
            case EtherType.IPv4:
                IPv4.Receive(netif, frame);
                break;
            default:
                netif.CountUnhandled();
                break;
        }
    }
}
