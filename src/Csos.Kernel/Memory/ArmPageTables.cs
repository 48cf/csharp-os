using Csos.Hardware.Arm64;

namespace Csos.Kernel.Memory;

/// <summary>
/// AArch64's translation table descriptors, with a 4 KiB granule and 48-bit addresses (the same
/// shape as x86-64's: level 4 here is its level 0, and a large page is a level 2 block), for the
/// kernel's half of the address space, TTBR1's. Memory types are MAIR_EL1 entries.
/// </summary>
internal static class ArmPageTables
{
    private const ulong Valid = 1UL << 0;
    /// <summary>Above the last level, the entry points to a table rather than mapping a block; at the last level, it maps a page (it must be set there).</summary>
    private const ulong TableOrPage = 1UL << 1;
    /// <summary>AttrIndx, bits 2 to 4: the entry of MAIR_EL1 with the memory's type and caching.</summary>
    private const int AttributeShift = 2;
    /// <summary>AP[2]: read only.</summary>
    private const ulong ReadOnly = 1UL << 7;
    /// <summary>SH = 0b11: inner shareable (what normal memory every CPU sees coherently must be).</summary>
    private const ulong InnerShareable = 3UL << 8;
    /// <summary>The access flag: unset, the first access faults (the kernel doesn't track accesses).</summary>
    private const ulong Accessed = 1UL << 10;
    /// <summary>PXN and UXN: not executable, at EL1 and at EL0.</summary>
    private const ulong PrivilegedNoExecute = 1UL << 53;
    private const ulong UnprivilegedNoExecute = 1UL << 54;

    /// <summary>The physical address in a descriptor: 48 bits, without LPA2.</summary>
    private const ulong AddressMask = 0x0000_FFFF_FFFF_F000UL;

    /// <summary>
    /// The MAIR_EL1 entries the kernel's mappings use: write-back normal memory, non-cacheable
    /// normal memory (for framebuffers: writes may be combined) and Device-nGnRnE (registers).
    /// The last three entries, which the bootloader's mappings don't use, so changing them doesn't
    /// change those while they're still in use.
    /// </summary>
    private const int WriteBack = 5, NonCacheable = 6, Device = 7;
    private const ulong MairMask = 0xFFFF_FF00_0000_0000;
    private const ulong MairValue = 0xFFUL << (8 * WriteBack) | 0x44UL << (8 * NonCacheable) | 0x00UL << (8 * Device);

    /// <summary>Checks the translation regime is the one these tables are for, and sets the memory types in MAIR_EL1.</summary>
    public static void InitializeCpu()
    {
        // TCR_EL1: TG1 (bits 30-31) 0b10 is a 4 KiB granule; T1SZ (bits 16-21) 16 is 48 bits.
        ulong tcr = SystemRegisters.ReadTcr();
        if ((tcr >> 30 & 3) != 2 || (tcr >> 16 & 63) != 16)
            Panic.Halt("paging: the kernel's half of the address space isn't 48 bits in 4 KiB pages");
        SystemRegisters.WriteMair(SystemRegisters.ReadMair() & ~MairMask | MairValue);
        SystemRegisters.InstructionBarrier();
    }

    public static void Activate(ulong root) => SystemRegisters.SwitchKernelTables(root);
    public static ulong Current => SystemRegisters.ReadTtbr1() & AddressMask;
    public static void InvalidatePage(ulong virt) => SystemRegisters.InvalidatePage(virt);

    public static ulong AddressOf(ulong entry) => entry & AddressMask;
    public static ulong Table(ulong physical) => physical & AddressMask | Valid | TableOrPage;
    public static bool IsLargePage(ulong entry) => (entry & TableOrPage) == 0;

    /// <summary>
    /// Makes descriptors just written visible to table walks, which may not see them until a
    /// barrier (and an instruction barrier, for instruction fetches from the new mapping).
    /// </summary>
    public static void Published() => SystemRegisters.TableWriteBarrier();

    public static ulong Page(ulong physical, PageAccess access, CacheMode cache, bool large)
    {
        ulong entry = physical & AddressMask | Valid | Accessed | UnprivilegedNoExecute | (large ? 0 : TableOrPage);
        if ((access & PageAccess.Write) == 0)
            entry |= ReadOnly;
        if ((access & PageAccess.Execute) == 0)
            entry |= PrivilegedNoExecute;
        int attribute = cache switch
        {
            CacheMode.WriteCombining => NonCacheable,
            CacheMode.Uncached => Device,
            _ => WriteBack,
        };
        entry |= (ulong)attribute << AttributeShift;
        // Device memory is outer shareable whatever SH says.
        if (cache != CacheMode.Uncached)
            entry |= InnerShareable;
        return entry;
    }
}
