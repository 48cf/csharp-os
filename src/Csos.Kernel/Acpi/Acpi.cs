using System.Collections.Generic;
using System.Runtime.InteropServices;
using Csos.Kernel.Boot;
using Csos.Kernel.Drivers;
using Csos.Kernel.Memory;

namespace Csos.Kernel.Acpi;

/// <summary>The header every ACPI system description table starts with.</summary>
[StructLayout(LayoutKind.Sequential, Pack = 1)]
internal unsafe struct TableHeader
{
    public uint Signature;
    public uint Length;
    public byte Revision;
    public byte Checksum;
    public fixed byte OemId[6];
    public fixed byte OemTableId[8];
    public uint OemRevision;
    public uint CreatorId;
    public uint CreatorRevision;
}

/// <summary>
/// ACPI's tables: the firmware's description of the machine. The bootloader says where the root
/// system description pointer (RSDP) is; it points to the XSDT (or, before ACPI 2.0, the RSDT),
/// which lists every other table. Only the tables are read, so far: there's no AML interpreter.
/// </summary>
internal static unsafe class Acpi
{
    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct Rsdp
    {
        public ulong Signature; // "RSD PTR "
        public byte Checksum;
        public fixed byte OemId[6];
        public byte Revision;   // 0 for ACPI 1.0 (just the RSDT), 2 for later ones
        public uint RsdtAddress;
        // ACPI 2.0 and later:
        public uint Length;
        public ulong XsdtAddress;
        public byte ExtendedChecksum;
    }

    private static List<ulong> s_tables;

    /// <summary>Whether the machine has ACPI tables (that checked out).</summary>
    public static bool Available => s_tables != null;

    /// <summary>Finds the tables. Logs them; without ACPI, logs that and leaves Available false.</summary>
    public static void Initialize()
    {
        var response = Limine.Rsdp;
        if (response == null || response->Address == 0)
        {
            Serial.WriteLine("csos: acpi: none");
            return;
        }
        ulong address = response->Address;
        if (address >= PhysicalMemory.DirectMapOffset)
            address -= PhysicalMemory.DirectMapOffset;
        var rsdp = (Rsdp*)KernelAddressSpace.MapPhysical(address, (ulong)sizeof(Rsdp), CacheMode.WriteBack);
        if (rsdp->Signature != 0x2052_5450_2044_5352 || !Checksum((byte*)rsdp, 20))
        {
            Serial.WriteLine("csos: acpi: the RSDP isn't valid");
            return;
        }

        // The XSDT lists 64-bit addresses, the RSDT 32-bit ones.
        bool extended = rsdp->Revision >= 2 && rsdp->XsdtAddress != 0 && Checksum((byte*)rsdp, rsdp->Length);
        var root = MapTable(extended ? rsdp->XsdtAddress : rsdp->RsdtAddress);
        if (root == null)
        {
            Serial.WriteLine("csos: acpi: the root table isn't valid");
            return;
        }
        int entrySize = extended ? 8 : 4;
        int count = (int)(root->Length - (uint)sizeof(TableHeader)) / entrySize;
        byte* entries = (byte*)(root + 1);
        var tables = new List<ulong>();
        var names = new List<string>();
        for (int i = 0; i < count; i++)
        {
            ulong table = extended ? *(ulong*)(entries + i * 8) : *(uint*)(entries + i * 4);
            var header = MapTable(table);
            if (header == null)
                continue;
            tables.Add(table);
            names.Add(SignatureText(header->Signature));
        }
        s_tables = tables;
        Serial.WriteLine($"csos: acpi: revision {rsdp->Revision}, tables {string.Join(" ", names.ToArray())}");
    }

    /// <summary>The table with the signature ("APIC" for the MADT), mapped; null if there's none.</summary>
    public static TableHeader* Find(string signature)
    {
        if (s_tables == null)
            return null;
        uint wanted = (uint)(signature[0] | signature[1] << 8 | signature[2] << 16 | signature[3] << 24);
        foreach (ulong table in s_tables)
        {
            var header = MapTable(table);
            if (header != null && header->Signature == wanted)
                return header;
        }
        return null;
    }

    /// <summary>The table at the physical address, mapped whole; null if its checksum is wrong.</summary>
    private static TableHeader* MapTable(ulong physical)
    {
        if (physical == 0)
            return null;
        var header = (TableHeader*)KernelAddressSpace.MapPhysical(physical, (ulong)sizeof(TableHeader), CacheMode.WriteBack);
        if (header->Length < sizeof(TableHeader))
            return null;
        KernelAddressSpace.MapPhysical(physical, header->Length, CacheMode.WriteBack);
        return Checksum((byte*)header, header->Length) ? header : null;
    }

    /// <summary>ACPI's checksums: the bytes add up to 0.</summary>
    private static bool Checksum(byte* bytes, uint length)
    {
        byte sum = 0;
        for (uint i = 0; i < length; i++)
            sum += bytes[i];
        return sum == 0;
    }

    private static string SignatureText(uint signature) =>
        new string(new[] { (char)(signature & 0xFF), (char)((signature >> 8) & 0xFF), (char)((signature >> 16) & 0xFF), (char)(signature >> 24) });
}
