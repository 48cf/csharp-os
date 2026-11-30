using System;
using Csos.Hardware;
using ArmRegisters = Csos.Hardware.Arm64.SystemRegisters;
using RiscVSupervisor = Csos.Hardware.RiscV.Supervisor;
using X64Registers = Csos.Hardware.X64.SystemRegisters;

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
/// large pages: x86-64's (whose root is the PML4), AArch64's with a 4 KiB granule and 48-bit
/// addresses (the same shape: level 4 here is its level 0, and a large page is a level 2 block),
/// or RISC-V's Sv48 (level 4 is its level 3; a large page is a megapage). On AArch64 they're the
/// kernel's half of the address space, TTBR1's. The tables are frames from PhysicalMemory,
/// reached through the direct map.
/// </summary>
internal static unsafe class Paging
{
    public const ulong PageSize = 4096;
    public const ulong LargePageSize = 2 * 1024 * 1024;

    // x86-64's page table entry bits.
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

    // AArch64's descriptor bits. Bit 0 (valid) is Present's; bit 1 says, above the last level,
    // that the entry points to a table rather than mapping a block, and at the last level that
    // it maps a page (it must be set there).
    private const ulong ArmTableOrPage = 1UL << 1;
    /// <summary>AttrIndx, bits 2 to 4: the entry of MAIR_EL1 with the memory's type and caching.</summary>
    private const int ArmAttributeShift = 2;
    /// <summary>AP[2]: read only.</summary>
    private const ulong ArmReadOnly = 1UL << 7;
    /// <summary>SH = 0b11: inner shareable (what normal memory every CPU sees coherently must be).</summary>
    private const ulong ArmInnerShareable = 3UL << 8;
    /// <summary>The access flag: unset, the first access faults (the kernel doesn't track accesses).</summary>
    private const ulong ArmAccessed = 1UL << 10;
    /// <summary>PXN and UXN: not executable, at EL1 and at EL0.</summary>
    private const ulong ArmPrivilegedNoExecute = 1UL << 53;
    private const ulong ArmUnprivilegedNoExecute = 1UL << 54;

    /// <summary>
    /// The MAIR_EL1 entries the kernel's mappings use: write-back normal memory, non-cacheable
    /// normal memory (for framebuffers: writes may be combined) and Device-nGnRnE (registers).
    /// The last three entries, which the bootloader's mappings don't use, so changing them doesn't
    /// change those while they're still in use.
    /// </summary>
    private const int ArmWriteBack = 5, ArmNonCacheable = 6, ArmDevice = 7;
    private const ulong ArmMairMask = 0xFFFF_FF00_0000_0000;
    private const ulong ArmMairValue = 0xFFUL << (8 * ArmWriteBack) | 0x44UL << (8 * ArmNonCacheable) | 0x00UL << (8 * ArmDevice);

    // RISC-V's PTE bits (bit 0, valid, is Present's). An entry with none of R, W and X points
    // to a table; one with any maps a page. A and D must be set already, or the access faults
    // (the kernel doesn't track them). Global: in every address space.
    private const ulong RiscVRead = 1UL << 1, RiscVWrite = 1UL << 2, RiscVExecute = 1UL << 3;
    private const ulong RiscVGlobal = 1UL << 5, RiscVAccessed = 1UL << 6, RiscVDirty = 1UL << 7;
    /// <summary>satp's mode for Sv48.</summary>
    private const ulong RiscVSv48 = 9UL << 60;

    /// <summary>The physical address in an entry (x86-64 has room for 52 bits; AArch64, without LPA2, 48).</summary>
    private static ulong AddressMask => Arch.IsX86_64 ? 0x000F_FFFF_FFFF_F000UL : 0x0000_FFFF_FFFF_F000UL;

    /// <summary>The physical address (of a table or a page) an entry has: in place on x86-64 and AArch64; RISC-V's is its page number, from bit 10.</summary>
    private static ulong AddressOf(ulong entry) =>
        Arch.IsRiscV64 ? (entry >> 10 & 0xFFF_FFFF_FFFF) << 12 : entry & AddressMask;

    /// <summary>A physical address as an entry has it.</summary>
    private static ulong Encode(ulong physical) =>
        Arch.IsRiscV64 ? (physical >> 12) << 10 : physical & AddressMask;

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
    /// Sets the CPU up for the kernel's page tables: on x86-64, no-execute pages (EFER.NXE) and
    /// the page attribute table, with write-combining at entry 5; on AArch64, the memory types
    /// in MAIR_EL1, after checking the translation regime is the one these tables are for.
    /// </summary>
    public static void InitializeCpu()
    {
        if (Arch.IsRiscV64)
        {
            // The bootloader's paging mode, which the kernel's tables keep.
            if ((RiscVSupervisor.ReadSatp() & 0xFUL << 60) != RiscVSv48)
                Panic.Halt("paging: the bootloader didn't turn on Sv48");
        }
        else if (Arch.IsX86_64)
        {
            X64Registers.WriteMsr(EferMsr, X64Registers.ReadMsr(EferMsr) | EferNoExecuteEnable);
            X64Registers.WriteMsr(PatMsr, PatValue);
        }
        else
        {
            // TCR_EL1: TG1 (bits 30-31) 0b10 is a 4 KiB granule; T1SZ (bits 16-21) 16 is 48 bits.
            ulong tcr = ArmRegisters.ReadTcr();
            if ((tcr >> 30 & 3) != 2 || (tcr >> 16 & 63) != 16)
                Panic.Halt("paging: the kernel's half of the address space isn't 48 bits in 4 KiB pages");
            ArmRegisters.WriteMair(ArmRegisters.ReadMair() & ~ArmMairMask | ArmMairValue);
            ArmRegisters.InstructionBarrier();
        }
    }

    /// <summary>A new, empty top-level table (the PML4): the root of a new address space. 0 if out of memory.</summary>
    public static ulong NewAddressSpace() => PhysicalMemory.AllocateZeroedFrame();

    /// <summary>Makes the address space the current one (on AArch64, the kernel's half: TTBR1).</summary>
    public static void Activate(ulong root)
    {
        if (Arch.IsX86_64)
            X64Registers.WriteCr3(root);
        else if (Arch.IsAArch64)
            ArmRegisters.SwitchKernelTables(root);
        else
            RiscVSupervisor.SwitchTables(RiscVSv48 | root >> 12);
    }

    /// <summary>The current address space's top-level table.</summary>
    public static ulong Current =>
        Arch.IsX86_64 ? X64Registers.ReadCr3() & AddressMask
        : Arch.IsAArch64 ? ArmRegisters.ReadTtbr1() & AddressMask
        : (RiscVSupervisor.ReadSatp() & 0xFFF_FFFF_FFFF) << 12;

    /// <summary>
    /// Maps the 4 KiB page at virt to the frame at physical. Returns false if a page table
    /// couldn't be allocated, or virt is already mapped.
    /// </summary>
    public static bool Map(ulong root, ulong virt, ulong physical, PageAccess access, CacheMode cache = CacheMode.WriteBack)
    {
        ulong* entry = Walk(root, virt, level: 1, create: true);
        if (entry == null || (*entry & Present) != 0)
            return false;
        *entry = Encode(physical) | Flags(access, cache, large: false);
        Published();
        return true;
    }

    /// <summary>Maps the 2 MiB large page at virt (which, like physical, must be 2 MiB aligned). Returns false as Map does.</summary>
    public static bool MapLarge(ulong root, ulong virt, ulong physical, PageAccess access, CacheMode cache = CacheMode.WriteBack)
    {
        ulong* entry = Walk(root, virt, level: 2, create: true);
        if (entry == null || (*entry & Present) != 0)
            return false;
        *entry = Encode(physical) | Flags(access, cache, large: true);
        Published();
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
        ulong physical = AddressOf(*entry);
        *entry = 0;
        if (root == Current)
        {
            if (Arch.IsX86_64)
                X64Registers.InvalidatePage(virt);
            else if (Arch.IsAArch64)
                ArmRegisters.InvalidatePage(virt);
            else
                RiscVSupervisor.InvalidatePage(virt);
        }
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
                // Tables allow everything; the last level's entry says what the page allows.
                *entry = Encode(next) | (Arch.IsX86_64 ? Present | Writable : Arch.IsAArch64 ? Present | ArmTableOrPage : Present);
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

    /// <summary>Whether an entry above the last level maps a large page (a block) rather than pointing to a table.</summary>
    private static bool IsLargePage(ulong entry) =>
        Arch.IsX86_64 ? (entry & Large) != 0
        : Arch.IsAArch64 ? (entry & ArmTableOrPage) == 0
        : (entry & (RiscVRead | RiscVWrite | RiscVExecute)) != 0;

    /// <summary>
    /// Makes entries just written visible to the CPU's table walks. x86-64's walks see them
    /// anyway; AArch64's may not until a barrier (and an instruction barrier, for instruction
    /// fetches from the new mapping). New entries need no TLB invalidation: TLBs don't hold
    /// invalid ones.
    /// </summary>
    private static void Published()
    {
        if (Arch.IsAArch64)
            ArmRegisters.TableWriteBarrier();
        else if (Arch.IsRiscV64)
            RiscVSupervisor.TableWriteBarrier();
    }

    private static ulong Flags(PageAccess access, CacheMode cache, bool large)
    {
        if (Arch.IsAArch64)
            return ArmFlags(access, cache, large);
        if (Arch.IsRiscV64)
            return RiscVFlags(access);
        ulong flags = Present | (large ? Large : 0);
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

    /// <summary>
    /// RISC-V's leaf entry bits: readable always, writable or executable as access says. How it's
    /// cached is the physical address's (its PMA): Svpbmt could say otherwise, which the kernel
    /// doesn't use yet, so device registers are uncached because the machine says they are.
    /// </summary>
    private static ulong RiscVFlags(PageAccess access)
    {
        ulong flags = Present | RiscVRead | RiscVGlobal | RiscVAccessed;
        if ((access & PageAccess.Write) != 0)
            flags |= RiscVWrite | RiscVDirty;
        if ((access & PageAccess.Execute) != 0)
            flags |= RiscVExecute;
        return flags;
    }

    private static ulong ArmFlags(PageAccess access, CacheMode cache, bool large)
    {
        ulong flags = Present | ArmAccessed | ArmUnprivilegedNoExecute | (large ? 0 : ArmTableOrPage);
        if ((access & PageAccess.Write) == 0)
            flags |= ArmReadOnly;
        if ((access & PageAccess.Execute) == 0)
            flags |= ArmPrivilegedNoExecute;
        int attribute = cache switch
        {
            CacheMode.WriteCombining => ArmNonCacheable,
            CacheMode.Uncached => ArmDevice,
            _ => ArmWriteBack,
        };
        flags |= (ulong)attribute << ArmAttributeShift;
        // Device memory is outer shareable whatever SH says.
        if (cache != CacheMode.Uncached)
            flags |= ArmInnerShareable;
        return flags;
    }
}
