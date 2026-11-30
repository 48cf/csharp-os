using System;
using Csos.Hardware;
using Csos.Kernel.Threading;

namespace Csos.Kernel.Memory;

/// <summary>What a mapping allows. Pages are always readable.</summary>
[Flags]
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
/// Four-level page tables, mapping virtual addresses to physical ones in 4 KiB pages or 2 MiB
/// large pages, in each architecture's format (X64PageTables, ArmPageTables, RiscVPageTables);
/// on AArch64 they're the kernel's half of the address space, TTBR1's. The tables are frames
/// from PhysicalMemory, reached through the direct map.
/// </summary>
internal static unsafe class Paging
{
    public const ulong PageSize = 4096;
    public const ulong LargePageSize = 2 * 1024 * 1024;

    /// <summary>Every format's valid bit: an entry without it maps nothing and points nowhere.</summary>
    private const ulong Present = 1UL << 0;

    // ---- The architecture's format ----

    /// <summary>Sets the CPU up for the kernel's page tables (or checks the bootloader did as they need).</summary>
    public static void InitializeCpu()
    {
        if (Arch.IsX86_64)
            X64PageTables.InitializeCpu();
        else if (Arch.IsAArch64)
            ArmPageTables.InitializeCpu();
        else
            RiscVPageTables.InitializeCpu();
    }

    /// <summary>Makes the address space the current one (on AArch64, the kernel's half: TTBR1).</summary>
    public static void Activate(ulong root)
    {
        if (Arch.IsX86_64)
            X64PageTables.Activate(root);
        else if (Arch.IsAArch64)
            ArmPageTables.Activate(root);
        else
            RiscVPageTables.Activate(root);
    }

    /// <summary>The current address space's top-level table.</summary>
    public static ulong Current =>
        Arch.IsX86_64 ? X64PageTables.Current : Arch.IsAArch64 ? ArmPageTables.Current : RiscVPageTables.Current;

    private static void InvalidatePage(ulong virt)
    {
        if (Arch.IsX86_64)
            X64PageTables.InvalidatePage(virt);
        else if (Arch.IsAArch64)
            ArmPageTables.InvalidatePage(virt);
        else
            RiscVPageTables.InvalidatePage(virt);
    }

    /// <summary>The physical address (of a table or a page) an entry has.</summary>
    private static ulong AddressOf(ulong entry) =>
        Arch.IsX86_64 ? X64PageTables.AddressOf(entry) : Arch.IsAArch64 ? ArmPageTables.AddressOf(entry) : RiscVPageTables.AddressOf(entry);

    /// <summary>An entry pointing to the table at the physical address.</summary>
    private static ulong Table(ulong physical) =>
        Arch.IsX86_64 ? X64PageTables.Table(physical) : Arch.IsAArch64 ? ArmPageTables.Table(physical) : RiscVPageTables.Table(physical);

    /// <summary>Whether an entry above the last level maps a large page (a block) rather than pointing to a table.</summary>
    private static bool IsLargePage(ulong entry) =>
        Arch.IsX86_64 ? X64PageTables.IsLargePage(entry) : Arch.IsAArch64 ? ArmPageTables.IsLargePage(entry) : RiscVPageTables.IsLargePage(entry);

    /// <summary>An entry mapping the page (or large page) at the physical address, as access and cache say.</summary>
    private static ulong Page(ulong physical, PageAccess access, CacheMode cache, bool large) =>
        Arch.IsX86_64 ? X64PageTables.Page(physical, access, cache, large)
        : Arch.IsAArch64 ? ArmPageTables.Page(physical, access, cache, large)
        : RiscVPageTables.Page(physical, access, cache, large);

    /// <summary>
    /// Makes entries just written visible to the CPU's table walks (x86-64's see them anyway).
    /// New entries need no TLB invalidation: TLBs don't hold invalid ones.
    /// </summary>
    private static void Published()
    {
        if (Arch.IsAArch64)
            ArmPageTables.Published();
        else if (Arch.IsRiscV64)
            RiscVPageTables.Published();
    }

    // ---- Walking them, the same for every format ----

    /// <summary>A new, empty top-level table (the PML4): the root of a new address space. 0 if out of memory.</summary>
    public static ulong NewAddressSpace() => PhysicalMemory.AllocateZeroedFrame();

    // What guards the tables, once there's a heap to create it on (before, nothing else runs).
    private static SpinLock s_lock;

    /// <summary>Has changes to page tables take a lock from now on: the heap calls this once it's up, before there are threads.</summary>
    public static void EnableLocking() => s_lock = new SpinLock("page tables");

    private static SpinLock.Scope Lock() => s_lock != null ? s_lock.Lock() : default;

    /// <summary>
    /// Maps the 4 KiB page at virt to the frame at physical. Returns false if a page table
    /// couldn't be allocated, or virt is already mapped.
    /// </summary>
    public static bool Map(ulong root, ulong virt, ulong physical, PageAccess access, CacheMode cache = CacheMode.WriteBack)
    {
        using var _ = Lock();
        return MapPage(root, virt, physical, access, cache, large: false);
    }

    /// <summary>Maps the 2 MiB large page at virt (which, like physical, must be 2 MiB aligned). Returns false as Map does.</summary>
    public static bool MapLarge(ulong root, ulong virt, ulong physical, PageAccess access, CacheMode cache = CacheMode.WriteBack)
    {
        using var _ = Lock();
        return MapPage(root, virt, physical, access, cache, large: true);
    }

    /// <summary>
    /// Maps [virt, virt + length) to [physical, physical + length), with large pages where both
    /// are 2 MiB aligned and 4 KiB pages elsewhere. The three must be page-aligned. Returns false as Map does.
    /// </summary>
    public static bool MapRange(ulong root, ulong virt, ulong physical, ulong length, PageAccess access, CacheMode cache = CacheMode.WriteBack)
    {
        using var _ = Lock();
        ulong offset = 0;
        while (offset < length)
        {
            ulong v = virt + offset;
            ulong p = physical + offset;
            bool large = v % LargePageSize == 0 && p % LargePageSize == 0 && length - offset >= LargePageSize;
            if (!MapPage(root, v, p, access, cache, large))
                return false;
            offset += large ? LargePageSize : PageSize;
        }
        return true;
    }

    /// <summary>Map's and MapLarge's work, with the lock held.</summary>
    private static bool MapPage(ulong root, ulong virt, ulong physical, PageAccess access, CacheMode cache, bool large)
    {
        ulong* entry = Walk(root, virt, level: large ? 2 : 1, create: true);
        if (entry == null || (*entry & Present) != 0)
            return false;
        *entry = Page(physical, access, cache, large);
        Published();
        return true;
    }

    /// <summary>
    /// Unmaps the 4 KiB page at virt, and returns the frame it mapped (0 if it wasn't mapped).
    /// Flushes the TLB's entry if the address space is the current one.
    /// </summary>
    public static ulong Unmap(ulong root, ulong virt)
    {
        using var _ = Lock();
        ulong* entry = Walk(root, virt, level: 1, create: false);
        if (entry == null || (*entry & Present) == 0)
            return 0;
        ulong physical = AddressOf(*entry);
        *entry = 0;
        if (root == Current)
            InvalidatePage(virt);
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
            if (level == 1 || (level <= 3 && IsLargePage(entry)))
            {
                ulong pageSize = 1UL << (12 + 9 * (level - 1));
                return (AddressOf(entry) & ~(pageSize - 1)) + virt % pageSize;
            }
            table = AddressOf(entry);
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
                *entry = Table(next);
                Published();
            }
            else if (IsLargePage(*entry))
            {
                return null;
            }
            table = AddressOf(*entry);
        }
        return (ulong*)PhysicalMemory.ToVirtual(table) + Index(virt, level);
    }

    /// <summary>The index of virt's entry in its level's table (4: the PML4, 1: a page table).</summary>
    private static ulong Index(ulong virt, int level) => (virt >> (12 + 9 * (level - 1))) & 511;
}
