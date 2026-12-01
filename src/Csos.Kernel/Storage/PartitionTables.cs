using System.Collections.Generic;
using System;
using System.Threading.Tasks;
using Csos.Kernel.Memory;

namespace Csos.Kernel.Storage;

/// <summary>
/// Finds the partitions on a disk, and adds them to <see cref="BlockDevices"/>: a GPT's, where
/// the MBR is a protective one (a partition of type 0xEE) and the GPT checks out; or else the
/// MBR's, primary and logical (in an extended partition's chain of EBRs). Block addresses in
/// both are in the disk's blocks.
/// </summary>
internal static class PartitionTables
{
    // MBR partition types.
    private const byte TypeEmpty = 0x00, TypeExtendedChs = 0x05, TypeExtendedLba = 0x0F, TypeLinuxExtended = 0x85, TypeGptProtective = 0xEE;

    private const ulong GptSignature = 0x5452415020494645; // "EFI PART"

    // The most entries a GPT may say it has, and the most EBRs followed: more is taken for a broken table.
    private const uint MaxGptEntries = 1024;
    private const int MaxLogicalPartitions = 128;

    /// <summary>Adds the partitions the disk's partition table describes (none, if it has none). Returns how many.</summary>
    public static async Task<int> ScanAsync(BlockDevice disk)
    {
        if (disk.BlockCount < 2)
            return 0;
        var mbr = await ReadAsync(disk, 0, 1);
        if (!IsMbr(mbr.Span))
            return 0;
        for (int i = 0; i < 4; i++)
        {
            if (mbr.Span[446 + i * 16 + 4] == TypeGptProtective)
            {
                int found = await ScanGptAsync(disk);
                if (found >= 0)
                    return found;
                Log.WriteLine($"csos: {disk.Name}: its MBR is GPT's protective one, but there's no valid GPT; using the MBR");
                break;
            }
        }
        return await ScanMbrAsync(disk, mbr);
    }

    /// <summary>Reads count blocks from the first one, into memory of their own.</summary>
    private static async Task<IoBuffer> ReadAsync(BlockDevice disk, ulong first, int count)
    {
        var buffer = new IoBuffer(count * disk.BlockSize);
        await disk.ReadAsync(first, buffer.ScatterGather);
        return buffer;
    }

    /// <summary>Whether the block starts with an MBR: the signature 0x55 0xAA at 510, and each entry's status 0 or 0x80 (a FAT boot sector has the signature, but not those).</summary>
    private static bool IsMbr(ReadOnlySpan<byte> block)
    {
        if (block[510] != 0x55 || block[511] != 0xAA)
            return false;
        for (int i = 0; i < 4; i++)
        {
            byte status = block[446 + i * 16];
            if (status != 0 && status != 0x80)
                return false;
        }
        return true;
    }

    private static async Task<int> ScanMbrAsync(BlockDevice disk, IoBuffer mbr)
    {
        int found = 0;
        ulong extendedStart = 0;
        for (int i = 0; i < 4; i++)
        {
            var (type, start, count) = ReadMbrEntry(mbr.Span, i);
            if (type == TypeEmpty || count == 0)
                continue;
            if (IsExtended(type))
            {
                extendedStart = start;
                continue;
            }
            if (TryAdd(disk, i + 1, start, count, PartitionScheme.Mbr, MbrTypeName(type), ""))
                found++;
        }
        if (extendedStart != 0)
            found += await ScanLogicalAsync(disk, extendedStart);
        return found;
    }

    /// <summary>
    /// The logical partitions: each EBR, from the extended partition's first block, has the
    /// partition (relative to the EBR) in its first entry, and the next EBR (relative to the
    /// extended partition) in its second.
    /// </summary>
    private static async Task<int> ScanLogicalAsync(BlockDevice disk, ulong extendedStart)
    {
        int found = 0;
        ulong ebr = extendedStart;
        for (int number = 5; number < 5 + MaxLogicalPartitions && ebr < disk.BlockCount; number++)
        {
            var block = await ReadAsync(disk, ebr, 1);
            if (block.Span[510] != 0x55 || block.Span[511] != 0xAA)
                break;
            var (type, start, count) = ReadMbrEntry(block.Span, 0);
            if (type != TypeEmpty && count != 0 && TryAdd(disk, number, ebr + start, count, PartitionScheme.Mbr, MbrTypeName(type), ""))
                found++;
            var (nextType, next, _) = ReadMbrEntry(block.Span, 1);
            if (!IsExtended(nextType) || next == 0)
                break;
            ebr = extendedStart + next;
        }
        return found;
    }

    private static (byte Type, ulong Start, ulong Count) ReadMbrEntry(ReadOnlySpan<byte> block, int index)
    {
        int entry = 446 + index * 16;
        return (block[entry + 4], ReadUInt32(block, entry + 8), ReadUInt32(block, entry + 12));
    }

    private static bool IsExtended(byte type) => type is TypeExtendedChs or TypeExtendedLba or TypeLinuxExtended;

    /// <summary>The GPT's partitions, from its header in block 1: -1 if the header or its entries don't check out.</summary>
    private static async Task<int> ScanGptAsync(BlockDevice disk)
    {
        var header = await ReadAsync(disk, 1, 1);
        if (!CheckGptHeader(header.Span, disk, out ulong entriesBlock, out uint entryCount, out uint entrySize, out ulong entriesBlocks))
            return -1;
        var entries = await ReadAsync(disk, entriesBlock, (int)entriesBlocks);
        if (Crc32(entries.Span, 0, (int)(entryCount * entrySize)) != ReadUInt32(header.Span, 88))
            return -1;
        return AddGptPartitions(disk, entries.Span, entryCount, entrySize);
    }

    /// <summary>Whether the GPT header checks out (zeroing its CRC field, to check it); and where its entries are.</summary>
    private static bool CheckGptHeader(Span<byte> header, BlockDevice disk, out ulong entriesBlock, out uint entryCount, out uint entrySize, out ulong entriesBlocks)
    {
        entriesBlock = entriesBlocks = 0;
        entryCount = entrySize = 0;
        uint headerSize = ReadUInt32(header, 12);
        if (ReadUInt64(header, 0) != GptSignature || headerSize < 92 || headerSize > header.Length)
            return false;
        uint headerCrc = ReadUInt32(header, 16);
        for (int i = 16; i < 20; i++)
            header[i] = 0;
        if (Crc32(header, 0, (int)headerSize) != headerCrc)
            return false;

        entriesBlock = ReadUInt64(header, 72);
        entryCount = ReadUInt32(header, 80);
        entrySize = ReadUInt32(header, 84);
        if (entryCount > MaxGptEntries || entrySize < 128 || entrySize % 8 != 0 || entrySize > 4096)
            return false;
        ulong entriesLength = (ulong)entryCount * entrySize;
        entriesBlocks = (entriesLength + (ulong)disk.BlockSize - 1) / (ulong)disk.BlockSize;
        return entriesBlock >= 2 && entriesBlock < disk.BlockCount && entriesBlocks <= disk.BlockCount - entriesBlock;
    }

    private static int AddGptPartitions(BlockDevice disk, ReadOnlySpan<byte> entries, uint entryCount, uint entrySize)
    {
        int found = 0;
        for (int i = 0; i < (int)entryCount; i++)
        {
            int entry = i * (int)entrySize;
            if (IsZero(entries, entry, 16))
                continue;
            ulong first = ReadUInt64(entries, entry + 32), last = ReadUInt64(entries, entry + 40);
            if (last < first)
            {
                Log.WriteLine($"csos: {disk.Name}: GPT partition {i + 1} ends (block {last}) before it starts ({first})");
                continue;
            }
            string type = FormatGuid(entries, entry);
            if (TryAdd(disk, i + 1, first, last - first + 1, PartitionScheme.Gpt, GptTypeName(type), ReadName(entries, entry + 56, 36)))
                found++;
        }
        return found;
    }

    /// <summary>Adds the partition, if it's on the disk: one that isn't is reported, and left out.</summary>
    private static bool TryAdd(BlockDevice disk, int number, ulong first, ulong count, PartitionScheme scheme, string type, string label)
    {
        if (first == 0 || first >= disk.BlockCount || count > disk.BlockCount - first)
        {
            Log.WriteLine($"csos: {disk.Name}: partition {number} (blocks {first}+{count}) isn't on the disk's {disk.BlockCount} blocks");
            return false;
        }
        BlockDevices.AddPartition(new Partition(disk, number, first, count, scheme, type, label));
        return true;
    }

    private static string MbrTypeName(byte type)
    {
        string name = type switch
        {
            0x01 => "FAT12",
            0x04 or 0x06 or 0x0E => "FAT16",
            0x07 => "NTFS or exFAT",
            0x0B or 0x0C => "FAT32",
            0x82 => "Linux swap",
            0x83 => "Linux",
            0xEF => "EFI system",
            _ => "",
        };
        return name.Length > 0 ? $"type 0x{type:x2} ({name})" : $"type 0x{type:x2}";
    }

    private static string GptTypeName(string guid)
    {
        string name = guid switch
        {
            "C12A7328-F81F-11D2-BA4B-00A0C93EC93B" => "EFI system",
            "21686148-6449-6E6F-744E-656564454649" => "BIOS boot",
            "EBD0A0A2-B9E5-4433-87C0-68B6B72699C7" => "basic data",
            "0FC63DAF-8483-4772-8E79-3D69D8477DE4" => "Linux filesystem",
            "0657FD6D-A4AB-43C4-84E5-0933C84B4F4F" => "Linux swap",
            _ => "",
        };
        return name.Length > 0 ? $"type {guid} ({name})" : $"type {guid}";
    }

    /// <summary>A GUID as GPT stores it (its first three fields little-endian, the rest as bytes), in the usual form.</summary>
    private static string FormatGuid(ReadOnlySpan<byte> bytes, int offset) =>
        $"{ReadUInt32(bytes, offset):X8}-{ReadUInt16(bytes, offset + 4):X4}-{ReadUInt16(bytes, offset + 6):X4}-"
        + $"{bytes[offset + 8]:X2}{bytes[offset + 9]:X2}-"
        + $"{bytes[offset + 10]:X2}{bytes[offset + 11]:X2}{bytes[offset + 12]:X2}{bytes[offset + 13]:X2}{bytes[offset + 14]:X2}{bytes[offset + 15]:X2}";

    /// <summary>A name of up to the UTF-16 code units, up to the first 0.</summary>
    private static string ReadName(ReadOnlySpan<byte> bytes, int offset, int maxLength)
    {
        var chars = new List<char>();
        for (int i = 0; i < maxLength; i++)
        {
            char c = (char)ReadUInt16(bytes, offset + i * 2);
            if (c == '\0')
                break;
            chars.Add(c);
        }
        return new string(chars.ToArray());
    }

    private static bool IsZero(ReadOnlySpan<byte> bytes, int offset, int count)
    {
        for (int i = 0; i < count; i++)
        {
            if (bytes[offset + i] != 0)
                return false;
        }
        return true;
    }

    /// <summary>The CRC-32 GPT checks its header and entries with (IEEE 802.3's, reflected).</summary>
    private static uint Crc32(ReadOnlySpan<byte> bytes, int offset, int count)
    {
        uint crc = 0xFFFFFFFF;
        for (int i = 0; i < count; i++)
        {
            crc ^= bytes[offset + i];
            for (int bit = 0; bit < 8; bit++)
                crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320 : crc >> 1;
        }
        return ~crc;
    }

    private static ushort ReadUInt16(ReadOnlySpan<byte> bytes, int offset) => (ushort)(bytes[offset] | bytes[offset + 1] << 8);

    private static uint ReadUInt32(ReadOnlySpan<byte> bytes, int offset) => ReadUInt16(bytes, offset) | (uint)ReadUInt16(bytes, offset + 2) << 16;

    private static ulong ReadUInt64(ReadOnlySpan<byte> bytes, int offset) => ReadUInt32(bytes, offset) | (ulong)ReadUInt32(bytes, offset + 4) << 32;
}
