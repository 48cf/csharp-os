using Csos.Hardware.RiscV;

namespace Csos.Kernel.Memory;

/// <summary>
/// RISC-V's Sv48 page table entries (level 4 here is its level 3; a large page is a megapage), as
/// the bootloader's paging mode has them. An entry's address is its page number, from bit 10.
/// </summary>
internal static class RiscVPageTables
{
    // An entry with none of R, W and X points to a table; one with any maps a page. A and D must
    // be set already, or the access faults (the kernel doesn't track them). Global: in every
    // address space.
    private const ulong Valid = 1UL << 0;
    private const ulong Read = 1UL << 1, Write = 1UL << 2, Execute = 1UL << 3;
    private const ulong Global = 1UL << 5, Accessed = 1UL << 6, Dirty = 1UL << 7;
    /// <summary>satp's mode for Sv48.</summary>
    private const ulong Sv48 = 9UL << 60;

    /// <summary>Checks the bootloader's paging mode is Sv48, which the kernel's tables keep.</summary>
    public static void InitializeCpu()
    {
        if ((Supervisor.ReadSatp() & 0xFUL << 60) != Sv48)
            Panic.Halt("paging: the bootloader didn't turn on Sv48");
    }

    public static void Activate(ulong root) => Supervisor.SwitchTables(Sv48 | root >> 12);
    public static ulong Current => (Supervisor.ReadSatp() & 0xFFF_FFFF_FFFF) << 12;
    public static void InvalidatePage(ulong virt) => Supervisor.InvalidatePage(virt);

    public static ulong AddressOf(ulong entry) => (entry >> 10 & 0xFFF_FFFF_FFFF) << 12;
    public static ulong Table(ulong physical) => Encode(physical) | Valid;
    public static bool IsLargePage(ulong entry) => (entry & (Read | Write | Execute)) != 0;

    /// <summary>Makes entries just written visible to table walks.</summary>
    public static void Published() => Supervisor.TableWriteBarrier();

    /// <summary>
    /// A leaf entry: readable always, writable or executable as access says. How it's cached is
    /// the physical address's (its PMA): Svpbmt could say otherwise, which the kernel doesn't use
    /// yet, so device registers are uncached because the machine says they are.
    /// </summary>
    public static ulong Page(ulong physical, PageAccess access, CacheMode cache, bool large)
    {
        ulong entry = Encode(physical) | Valid | Read | Global | Accessed;
        if ((access & PageAccess.Write) != 0)
            entry |= Write | Dirty;
        if ((access & PageAccess.Execute) != 0)
            entry |= Execute;
        return entry;
    }

    private static ulong Encode(ulong physical) => (physical >> 12) << 10;
}
