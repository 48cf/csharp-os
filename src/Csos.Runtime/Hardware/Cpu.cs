using static Csos.Hardware.Architecture;

namespace Csos.Hardware;

#pragma warning disable CS0626 // extern without DllImport: csosc emits these inline

/// <summary>
/// What every processor csos runs on can do, each the architecture's own instruction (see
/// InlineAssemblyAttribute). What only one architecture has is in its own namespace
/// (Csos.Hardware.X64, Csos.Hardware.Arm64, Csos.Hardware.RiscV).
/// </summary>
public static class Cpu
{
    /// <summary>Waits for the next interrupt (hlt, wfi).</summary>
    [InlineAssembly(X86_64, "hlt", "~{memory}")]
    [InlineAssembly(AArch64, "wfi", "~{memory}")]
    [InlineAssembly(RiscV64, "wfi", "~{memory}")]
    public static extern void Halt();

    /// <summary>Masks interrupts (cli; on AArch64, IRQs and FIQs in DAIF; on RISC-V, sstatus.SIE).</summary>
    [InlineAssembly(X86_64, "cli", "~{memory}")]
    [InlineAssembly(AArch64, "msr daifset, #3", "~{memory}")]
    [InlineAssembly(RiscV64, "csrci sstatus, 2", "~{memory}")]
    public static extern void DisableInterrupts();

    /// <summary>Unmasks interrupts (sti; on AArch64, IRQs and FIQs in DAIF; on RISC-V, sstatus.SIE).</summary>
    [InlineAssembly(X86_64, "sti", "~{memory}")]
    [InlineAssembly(AArch64, "msr daifclr, #3", "~{memory}")]
    [InlineAssembly(RiscV64, "csrsi sstatus, 2", "~{memory}")]
    public static extern void EnableInterrupts();

    /// <summary>
    /// Enables interrupts and waits for the next one, without an interrupt slipping in between
    /// to be slept through: the way to wait after checking, with interrupts disabled, that
    /// there's nothing to do. On x86-64, sti takes effect only after the next instruction (hlt);
    /// on AArch64 and RISC-V, wfi wakes for an interrupt even while it's masked, which is taken
    /// once interrupts are unmasked after it.
    /// </summary>
    [InlineAssembly(X86_64, "sti\n\thlt", "~{memory}")]
    [InlineAssembly(AArch64, "wfi\n\tmsr daifclr, #3", "~{memory}")]
    [InlineAssembly(RiscV64, "wfi\n\tcsrsi sstatus, 2", "~{memory}")]
    public static extern void EnableInterruptsAndHalt();

    /// <summary>A hint inside spin loops (pause, yield; on RISC-V, Zihintpause's pause, a no-op without it).</summary>
    [InlineAssembly(X86_64, "pause", "")]
    [InlineAssembly(AArch64, "yield", "")]
    [InlineAssembly(RiscV64, ".4byte 0x0100000f", "")]
    public static extern void Pause();

    /// <summary>
    /// Raises a breakpoint exception (int3, vector 3; brk and ebreak, whose exceptions return to
    /// the instruction itself, so their handlers must step over it).
    /// </summary>
    [InlineAssembly(X86_64, "int3", "~{memory}")]
    [InlineAssembly(AArch64, "brk #0", "~{memory}")]
    [InlineAssembly(RiscV64, "ebreak", "~{memory}")]
    public static extern void Breakpoint();

    /// <summary>Whether interrupts are enabled: RFLAGS.IF, DAIF's I clear, or sstatus.SIE.</summary>
    public static bool InterruptsEnabled =>
        Arch.IsX86_64 ? (ReadInterruptState() & (1 << 9)) != 0
        : Arch.IsAArch64 ? (ReadInterruptState() & (1 << 7)) == 0
        : (ReadInterruptState() & (1 << 1)) != 0;

    /// <summary>Where the architecture says whether interrupts are enabled: RFLAGS, DAIF, or sstatus.</summary>
    [InlineAssembly(X86_64, "pushfq\n\tpopq $0", "=r,~{memory}")]
    [InlineAssembly(AArch64, "mrs $0, daif", "=r,~{memory}")]
    [InlineAssembly(RiscV64, "csrr $0, sstatus", "=r,~{memory}")]
    private static extern ulong ReadInterruptState();
}
