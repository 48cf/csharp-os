using static Csos.Hardware.Architecture;

namespace Csos.Hardware.RiscV;

// RISC-V instructions: each call becomes the instruction itself (see InlineAssemblyAttribute).
#pragma warning disable CS0626 // extern without DllImport: csosc emits these inline

/// <summary>What only RISC-V processors have: S-mode's CSRs and TLB maintenance. (What every processor has is Csos.Hardware.Cpu.)</summary>
public static class Supervisor
{
    /// <summary>satp: the paging mode (bits 60 to 63: 8 Sv39, 9 Sv48, 10 Sv57), ASID, and the root table's page number.</summary>
    [InlineAssembly(RiscV64, "csrr $0, satp", "=r,~{memory}")] public static extern ulong ReadSatp();

    /// <summary>Switches to the page tables satp's value names, and drops every TLB entry (the stores that wrote the tables are done first).</summary>
    [InlineAssembly(RiscV64, "sfence.vma\n\tcsrw satp, $0\n\tsfence.vma", "r,~{memory}")]
    public static extern void SwitchTables(ulong satp);

    /// <summary>Drops the TLB's entries for the page holding the address.</summary>
    [InlineAssembly(RiscV64, "sfence.vma $0, zero", "r,~{memory}")] public static extern void InvalidatePage(ulong address);

    /// <summary>Orders page table stores before the table walks after it (sfence.vma, which also drops cached entries).</summary>
    [InlineAssembly(RiscV64, "sfence.vma", "~{memory}")] public static extern void TableWriteBarrier();

    /// <summary>Sets bits of sstatus: FS (bits 13 and 14) says whether the FP registers may be used, SIE whether interrupts are enabled.</summary>
    [InlineAssembly(RiscV64, "csrs sstatus, $0", "r,~{memory}")] public static extern void SetStatus(ulong bits);

    /// <summary>stvec: where traps go (direct mode: the address, 4-byte aligned).</summary>
    [InlineAssembly(RiscV64, "csrw stvec, $0", "r,~{memory}")] public static extern void WriteTrapVector(ulong address);

    /// <summary>Sets and clears bits of sie: which interrupts (by cause: 1 software, 5 timer, 9 external) are enabled.</summary>
    [InlineAssembly(RiscV64, "csrs sie, $0", "r,~{memory}")] public static extern void EnableInterrupts(ulong causes);
    [InlineAssembly(RiscV64, "csrc sie, $0", "r,~{memory}")] public static extern void DisableInterrupts(ulong causes);

    /// <summary>time: the timer's count, at the device tree's timebase-frequency.</summary>
    [InlineAssembly(RiscV64, "rdtime $0", "=r,~{memory}")] public static extern ulong ReadTime();

    /// <summary>
    /// The SBI's set_timer (the TIME extension, 0x54494D45, function 0): a timer interrupt (cause
    /// 5) once time reaches the value, which also clears the one pending. Returns the SBI's error (0: none).
    /// </summary>
    [InlineAssembly(RiscV64, "li a7, 0x54494D45\n\tli a6, 0\n\tecall", "={x10},{x10},~{x11},~{x16},~{x17},~{memory}")]
    public static extern long SetTimer(ulong time);

    /// <summary>Clears bits of sip: which interrupts are pending (only the software interrupt's, cause 1, is software's to clear).</summary>
    [InlineAssembly(RiscV64, "csrc sip, $0", "r,~{memory}")] public static extern void ClearPending(ulong causes);

    /// <summary>
    /// The SBI's send_ipi (the IPI extension, 0x735049, function 0): a software interrupt (cause 1)
    /// on the harts in the mask, whose bit 0 is the hart base. Returns the SBI's error (0: none).
    /// </summary>
    [InlineAssembly(RiscV64, "li a7, 0x735049\n\tli a6, 0\n\tecall", "={x10},{x10},{x11},~{x16},~{x17},~{memory}")]
    public static extern long SendIpi(ulong hartMask, ulong hartBase);
}
