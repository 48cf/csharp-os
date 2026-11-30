using Csos.Hardware.X64;

namespace Csos.Kernel.Memory;

/// <summary>What a mapping allows. Pages are always readable.</summary>
[System.Flags]
internal enum PageAccess
{
    Read = 0,
    Write = 1,
    Execute = 2,
}

/// <summary>How the CPU caches a mapping's memory.</summary>
internal enum CacheMode
{
    WriteBack,
    /// <summary>Writes are combined in buffers and not cached: for framebuffers.</summary>
    WriteCombining,
    /// <summary>For memory-mapped device registers.</summary>
    Uncached,
}

/// <summary>
/// x86-64 four-level page tables: an address space's PML4, mapping virtual addresses to physical
/// ones in 4 KiB pages or 2 MiB large pages. The tables are frames from PhysicalMemory, reached
/// through the direct map.
/// </summary>
internal static unsafe class Paging
{
    public const ulong PageSize = 4096;
    public const ulong LargePageSize = 2 * 1024 * 1024;

    // Page table entry bits.
    private const ulong Present = 1UL << 0;
    private const ulong Writable = 1UL << 1;
    private const ulong WriteThrough = 1UL << 3;
    private const ulong CacheDisable = 1UL << 4;
    /// <summary>In a level 2 (or 3) entry: maps a large page rather than pointing to a table.</summary>
    private const ulong Large = 1UL << 7;
    /// <summary>The PAT bit: bit 7 in a 4 KiB page's entry, bit 12 in a large page's.</summary>
    private const ulong PatSmall = 1UL << 7;
    private const ulong PatLarge = 1UL << 12;
    private const ulong NoExecute = 1UL << 63;
    private const ulong AddressMask = 0x000F_FFFF_FFFF_F000;

    private const uint EferMsr = 0xC000_0080;
    private const ulong EferNoExecuteEnable = 1UL << 11;
    private const uint PatMsr = 0x277;

    /// <summary>
    /// The PAT the kernel sets: entry 0 write-back, 1 write-through, 2 uncached-minus, 3
    /// uncached (the reset values, which PWT and PCD alone select), 4 write-protected, 5
    /// write-combining (PAT and PWT set).
    /// </summary>
    private const ulong PatValue = 0x06UL | 0x04UL << 8 | 0x07UL << 16 | 0x00UL << 24 | 0x05UL << 32 | 0x01UL << 40 | 0x07UL << 48 | 0x00UL << 56;

    /// <summary>
    /// Sets the CPU up for the kernel's page tables: no-execute pages (EFER.NXE) and the
    /// page attribute table, with write-combining at entry 5.
    /// </summary>
    public static void InitializeCpu()
    {
        SystemRegisters.WriteMsr(EferMsr, SystemRegisters.ReadMsr(EferMsr) | EferNoExecuteEnable);
        SystemRegisters.WriteMsr(PatMsr, PatValue);
    }

    /// <summary>A new, empty PML4: the root of a new address space. 0 if out of memory.</summary>
    public static ulong NewAddressSpace() => PhysicalMemory.AllocateZeroedFrame();

    /// <summary>Makes the address space the current one.</summary>
    public static void Activate(ulong root) => SystemRegisters.WriteCr3(root);

    /// <summary>The current address space's PML4.</summary>
    public static ulong Current => SystemRegisters.ReadCr3() & AddressMask;

    /// <summary>
    /// Maps the 4 KiB page at virt to the frame at physical. Returns false if a page table
    /// couldn't be allocated, or virt is already mapped.
    /// </summary>
    public static bool Map(ulong root, ulong virt, ulong physical, PageAccess access, CacheMode cache = CacheMode.WriteBack)
    {
        ulong* entry = Walk(root, virt, level: 1, create: true);
        if (entry == null || (*entry & Present) != 0)
            return false;
        *entry = (physical & AddressMask) | Flags(access, cache, large: false);
        return true;
    }

    /// <summary>Maps the 2 MiB large page at virt (which, like physical, must be 2 MiB aligned). Returns false as Map does.</summary>
    public static bool MapLarge(ulong root, ulong virt, ulong physical, PageAccess access, CacheMode cache = CacheMode.WriteBack)
    {
        ulong* entry = Walk(root, virt, level: 2, create: true);
        if (entry == null || (*entry & Present) != 0)
            return false;
        *entry = (physical & AddressMask) | Flags(access, cache, large: true) | Large;
        return true;
    }

    /// <summary>
    /// Maps [virt, virt + length) to [physical, physical + length), with large pages where both
    /// are 2 MiB aligned and 4 KiB pages elsewhere. The three must be page-aligned. Returns false as Map does.
    /// </summary>
    public static bool MapRange(ulong root, ulong virt, ulong physical, ulong length, PageAccess access, CacheMode cache = CacheMode.WriteBack)
    {
        ulong offset = 0;
        while (offset < length)
        {
            ulong v = virt + offset;
            ulong p = physical + offset;
            bool ok;
            if (v % LargePageSize == 0 && p % LargePageSize == 0 && length - offset >= LargePageSize)
            {
                ok = MapLarge(root, v, p, access, cache);
                offset += LargePageSize;
            }
            else
            {
                ok = Map(root, v, p, access, cache);
                offset += PageSize;
            }
            if (!ok)
                return false;
        }
        return true;
    }

    /// <summary>
    /// Unmaps the 4 KiB page at virt, and returns the frame it mapped (0 if it wasn't mapped).
    /// Flushes the TLB's entry if the address space is the current one.
    /// </summary>
    public static ulong Unmap(ulong root, ulong virt)
    {
        ulong* entry = Walk(root, virt, level: 1, create: false);
        if (entry == null || (*entry & Present) == 0)
            return 0;
        ulong physical = *entry & AddressMask;
        *entry = 0;
        if (root == Current)
            SystemRegisters.InvalidatePage(virt);
        return physical;
    }

    /// <summary>The physical address virt maps to, or ulong.MaxValue if it isn't mapped.</summary>
    public static ulong Translate(ulong root, ulong virt)
    {
        ulong table = root;
        for (int level = 4; level >= 1; level--)
        {
            ulong entry = ((ulong*)PhysicalMemory.ToVirtual(table))[Index(virt, level)];
            if ((entry & Present) == 0)
                return ulong.MaxValue;
            if (level == 1 || (level <= 3 && (entry & Large) != 0))
            {
                ulong pageSize = 1UL << (12 + 9 * (level - 1));
                return (entry & AddressMask & ~(pageSize - 1)) + virt % pageSize;
            }
            table = entry & AddressMask;
        }
        return ulong.MaxValue;
    }

    /// <summary>
    /// The entry for virt in its level 1 (4 KiB page) or level 2 (large page) table, creating
    /// the tables on the way if create is set. Null if a table is missing (and not created, or
    /// out of memory), or a large page is in the way.
    /// </summary>
    private static ulong* Walk(ulong root, ulong virt, int level, bool create)
    {
        ulong table = root;
        for (int current = 4; current > level; current--)
        {
            ulong* entry = (ulong*)PhysicalMemory.ToVirtual(table) + Index(virt, current);
            if ((*entry & Present) == 0)
            {
                if (!create)
                    return null;
                ulong next = PhysicalMemory.AllocateZeroedFrame();
                if (next == 0)
                    return null;
                // Tables allow everything; the last level's entry says what the page allows.
                *entry = next | Present | Writable;
            }
            else if ((*entry & Large) != 0)
            {
                return null;
            }
            table = *entry & AddressMask;
        }
        return (ulong*)PhysicalMemory.ToVirtual(table) + Index(virt, level);
    }

    /// <summary>The index of virt's entry in its level's table (4: the PML4, 1: a page table).</summary>
    private static ulong Index(ulong virt, int level) => (virt >> (12 + 9 * (level - 1))) & 511;

    private static ulong Flags(PageAccess access, CacheMode cache, bool large)
    {
        ulong flags = Present;
        if ((access & PageAccess.Write) != 0)
            flags |= Writable;
        if ((access & PageAccess.Execute) == 0)
            flags |= NoExecute;
        flags |= cache switch
        {
            CacheMode.WriteCombining => (large ? PatLarge : PatSmall) | WriteThrough, // PAT entry 5
            CacheMode.Uncached => CacheDisable | WriteThrough,                         // PAT entry 3
            _ => 0,                                                                    // PAT entry 0
        };
        return flags;
    }
}
