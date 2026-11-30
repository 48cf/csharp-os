using System;

namespace Csos.Kernel.Network;

/// <summary>
/// The Internet checksum (IPv4's, ICMP's, UDP's, TCP's): the ones' complement of the ones'
/// complement sum of the bytes as 16-bit big-endian words. A header with its checksum in it
/// sums to 0.
/// </summary>
internal static class InternetChecksum
{
    /// <summary>Adds the bytes to a running sum (an odd last byte is the high half of a word); start from 0.</summary>
    public static uint Add(uint sum, ReadOnlySpan<byte> bytes)
    {
        int i = 0;
        for (; i + 1 < bytes.Length; i += 2)
            sum += (uint)(bytes[i] << 8 | bytes[i + 1]);
        if (i < bytes.Length)
            sum += (uint)bytes[i] << 8;
        // Folded as it goes, so it can't overflow however many bytes come.
        return (sum & 0xFFFF) + (sum >> 16);
    }

    /// <summary>Adds a 16-bit word to a running sum.</summary>
    public static uint Add(uint sum, ushort word)
    {
        sum += word;
        return (sum & 0xFFFF) + (sum >> 16);
    }

    /// <summary>The checksum of a running sum.</summary>
    public static ushort Finish(uint sum)
    {
        while (sum >> 16 != 0)
            sum = (sum & 0xFFFF) + (sum >> 16);
        return (ushort)~sum;
    }

    public static ushort Compute(ReadOnlySpan<byte> bytes) => Finish(Add(0, bytes));
}
