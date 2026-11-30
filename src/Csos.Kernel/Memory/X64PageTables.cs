using Csos.Hardware.X64;

namespace Csos.Kernel.Memory;

/// <summary>
/// x86-64's page table entries (the root is the PML4), with no-execute pages and the page
/// attribute table set up for the kernel's cache modes.
/// </summary>
internal static class X64PageTables
{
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

    /// <summary>The physical address in an entry: there's room for 52 bits.</summary>
    private const ulong AddressMask = 0x000F_FFFF_FFFF_F000UL;

    private const uint EferMsr = 0xC000_0080;
    private const ulong EferNoExecuteEnable = 1UL << 11;
    private const uint PatMsr = 0x277;

    /// <summary>
    /// The PAT the kernel sets: entry 0 write-back, 1 write-through, 2 uncached-minus, 3
    /// uncached (the reset values, which PWT and PCD alone select), 4 write-protected, 5
    /// write-combining (PAT and PWT set).
    /// </summary>
    private const ulong PatValue = 0x06UL | 0x04UL << 8 | 0x07UL << 16 | 0x00UL << 24 | 0x05UL << 32 | 0x01UL << 40 | 0x07UL << 48 | 0x00UL << 56;

    /// <summary>Turns on no-execute pages (EFER.NXE), and sets the PAT, with write-combining at entry 5.</summary>
    public static void InitializeCpu()
    {
        SystemRegisters.WriteMsr(EferMsr, SystemRegisters.ReadMsr(EferMsr) | EferNoExecuteEnable);
        SystemRegisters.WriteMsr(PatMsr, PatValue);
    }

    public static void Activate(ulong root) => SystemRegisters.WriteCr3(root);
    public static ulong Current => SystemRegisters.ReadCr3() & AddressMask;
    public static void InvalidatePage(ulong virt) => SystemRegisters.InvalidatePage(virt);

    public static ulong AddressOf(ulong entry) => entry & AddressMask;

    /// <summary>An entry pointing to a table: tables allow everything, the last level's entry says what the page allows.</summary>
    public static ulong Table(ulong physical) => physical & AddressMask | Present | Writable;

    public static bool IsLargePage(ulong entry) => (entry & Large) != 0;

    /// <summary>An entry mapping a page (or a large one) as access and cache say: cache modes are PAT entries.</summary>
    public static ulong Page(ulong physical, PageAccess access, CacheMode cache, bool large)
    {
        ulong entry = physical & AddressMask | Present | (large ? Large : 0);
        if ((access & PageAccess.Write) != 0)
            entry |= Writable;
        if ((access & PageAccess.Execute) == 0)
            entry |= NoExecute;
        entry |= cache switch
        {
            CacheMode.WriteCombining => (large ? PatLarge : PatSmall) | WriteThrough, // PAT entry 5
            CacheMode.Uncached => CacheDisable | WriteThrough,                         // PAT entry 3
            _ => 0,                                                                    // PAT entry 0
        };
        return entry;
    }
}
