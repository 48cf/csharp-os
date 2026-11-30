using static Csos.Hardware.Architecture;

namespace Csos.Hardware.Arm64;

// AArch64 instructions: each call becomes the instruction itself (see InlineAssemblyAttribute).
#pragma warning disable CS0626 // extern without DllImport: csosc emits these inline

/// <summary>What only AArch64 processors have: EL1's system registers, barriers, TLB maintenance. (What every processor has is Csos.Hardware.Cpu.)</summary>
public static class SystemRegisters
{
    /// <summary>TCR_EL1: the translation regime (granule and address size of each half).</summary>
    [InlineAssembly(AArch64, "mrs $0, tcr_el1", "=r,~{memory}")] public static extern ulong ReadTcr();
    /// <summary>MAIR_EL1: the memory types and caching that page table entries' AttrIndx picks from.</summary>
    [InlineAssembly(AArch64, "mrs $0, mair_el1", "=r,~{memory}")] public static extern ulong ReadMair();
    [InlineAssembly(AArch64, "msr mair_el1, $0", "r,~{memory}")] public static extern void WriteMair(ulong value);
    /// <summary>TTBR1_EL1: the table the upper half of the address space (the kernel's) is translated by.</summary>
    [InlineAssembly(AArch64, "mrs $0, ttbr1_el1", "=r,~{memory}")] public static extern ulong ReadTtbr1();

    /// <summary>
    /// Switches the upper half's tables (TTBR1_EL1) and drops every TLB entry: once the stores
    /// that wrote the tables are done (dsb), and before anything uses the new mappings (isb).
    /// </summary>
    [InlineAssembly(AArch64, "dsb ishst\n\tmsr ttbr1_el1, $0\n\tisb\n\ttlbi vmalle1\n\tdsb ish\n\tisb", "r,~{memory}")]
    public static extern void SwitchKernelTables(ulong root);

    /// <summary>Drops the TLB's entries for the page holding the address, whatever their ASID.</summary>
    public static void InvalidatePage(ulong address) => InvalidatePageNumber((address >> 12) & ((1UL << 44) - 1));

    /// <summary>tlbi vaae1: its operand is the page number (VA[55:12]) in its low 44 bits; the bits above are a level hint (0: none) and RES0.</summary>
    [InlineAssembly(AArch64, "dsb ishst\n\ttlbi vaae1, $0\n\tdsb ish\n\tisb", "r,~{memory}")]
    private static extern void InvalidatePageNumber(ulong operand);

    /// <summary>Waits for page table stores to be done, so the table walker sees them (dsb ishst), then synchronizes the instruction stream (isb).</summary>
    [InlineAssembly(AArch64, "dsb ishst\n\tisb", "~{memory}")] public static extern void TableWriteBarrier();

    /// <summary>CPACR_EL1: which of FP/SIMD (FPEN, bits 20 and 21) and SVE EL1 may use without trapping.</summary>
    [InlineAssembly(AArch64, "mrs $0, cpacr_el1", "=r,~{memory}")] public static extern ulong ReadCpacr();
    [InlineAssembly(AArch64, "msr cpacr_el1, $0\n\tisb", "r,~{memory}")] public static extern void WriteCpacr(ulong value);

    /// <summary>VBAR_EL1: the exception vector table (2 KiB aligned).</summary>
    [InlineAssembly(AArch64, "msr vbar_el1, $0\n\tisb", "r,~{memory}")] public static extern void WriteVbar(ulong address);

    /// <summary>CurrentEL: the exception level running; 1: EL1; 2: EL2, under VHE.</summary>
    public static ulong ReadCurrentEl()
    {
        [InlineAssembly(AArch64, "mrs $0, CurrentEL", "=r")] static extern ulong ReadCurrentEl();
        return (ReadCurrentEl() >> 2) & 0x3;
    }

    /// <summary>MPIDR_EL1: this processor's affinity (Aff0 to Aff2 in bits 0 to 23, Aff3 in bits 32 to 39).</summary>
    [InlineAssembly(AArch64, "mrs $0, mpidr_el1", "=r")] public static extern ulong ReadMpidr();

    /// <summary>isb: what follows sees the effect of system register writes before it.</summary>
    [InlineAssembly(AArch64, "isb", "~{memory}")] public static extern void InstructionBarrier();
}

/// <summary>A GICv3's CPU interface: its system registers (ICC_*), through which this processor takes and finishes interrupts.</summary>
public static class GicCpuInterface
{
    /// <summary>ICC_SRE_EL1: bit 0 says the CPU interface is reached through system registers (rather than memory).</summary>
    [InlineAssembly(AArch64, "mrs $0, icc_sre_el1", "=r,~{memory}")] public static extern ulong ReadSre();
    [InlineAssembly(AArch64, "msr icc_sre_el1, $0\n\tisb", "r,~{memory}")] public static extern void WriteSre(ulong value);
    /// <summary>ICC_PMR_EL1: the priority mask; interrupts of higher priority (lower values) than it are signaled.</summary>
    [InlineAssembly(AArch64, "msr icc_pmr_el1, $0", "r,~{memory}")] public static extern void WritePriorityMask(ulong value);
    /// <summary>ICC_BPR1_EL1: how much of Group 1 interrupts' priority decides preemption.</summary>
    [InlineAssembly(AArch64, "msr icc_bpr1_el1, $0", "r,~{memory}")] public static extern void WriteBinaryPoint1(ulong value);
    /// <summary>ICC_CTLR_EL1: EOImode (bit 1) 0: writing EOIR both drops the priority and deactivates the interrupt.</summary>
    [InlineAssembly(AArch64, "msr icc_ctlr_el1, $0", "r,~{memory}")] public static extern void WriteControl(ulong value);
    /// <summary>ICC_IGRPEN0_EL1 and ICC_IGRPEN1_EL1: whether Group 0 (FIQs, with one security state) and Group 1 (IRQs) interrupts are signaled.</summary>
    [InlineAssembly(AArch64, "msr icc_igrpen0_el1, $0\n\tisb", "r,~{memory}")] public static extern void WriteGroup0Enable(ulong value);
    [InlineAssembly(AArch64, "msr icc_igrpen1_el1, $0\n\tisb", "r,~{memory}")] public static extern void WriteGroup1Enable(ulong value);
    /// <summary>ICC_IAR0_EL1 and ICC_IAR1_EL1: acknowledge the highest priority pending Group 0 or Group 1 interrupt; its INTID (1020 to 1023: none).</summary>
    [InlineAssembly(AArch64, "mrs $0, icc_iar0_el1", "=r,~{memory}")] public static extern ulong AcknowledgeGroup0();
    [InlineAssembly(AArch64, "mrs $0, icc_iar1_el1", "=r,~{memory}")] public static extern ulong AcknowledgeGroup1();
    /// <summary>ICC_EOIR0_EL1 and ICC_EOIR1_EL1: the end of the interrupt with the INTID.</summary>
    [InlineAssembly(AArch64, "msr icc_eoir0_el1, $0\n\tisb", "r,~{memory}")] public static extern void EndGroup0(ulong intid);
    [InlineAssembly(AArch64, "msr icc_eoir1_el1, $0\n\tisb", "r,~{memory}")] public static extern void EndGroup1(ulong intid);
    /// <summary>
    /// ICC_SGI1R_EL1: sends a Group 1 SGI: its INTID in bits 24-27, to the processors in the
    /// target list (bits 0-15, by Aff0) whose other affinity fields are Aff1 (16-23), Aff2 (32-39) and Aff3 (48-55).
    /// </summary>
    [InlineAssembly(AArch64, "dsb ishst\n\tmsr icc_sgi1r_el1, $0\n\tisb", "r,~{memory}")] public static extern void SendGroup1Sgi(ulong value);
}

/// <summary>
/// The generic timer: its counter, and its virtual timer (at EL2 under VHE, these registers are
/// the EL2 virtual timer's, whose interrupt is another).
/// </summary>
public static class GenericTimer
{
    /// <summary>CNTFRQ_EL0: the counter's frequency, in Hz.</summary>
    [InlineAssembly(AArch64, "mrs $0, cntfrq_el0", "=r")] public static extern ulong ReadFrequency();
    /// <summary>CNTVCT_EL0: the virtual count, after the reads before it (isb).</summary>
    [InlineAssembly(AArch64, "isb\n\tmrs $0, cntvct_el0", "=r,~{memory}")] public static extern ulong ReadVirtualCount();
    /// <summary>CNTV_CVAL_EL0: the count the virtual timer fires at.</summary>
    [InlineAssembly(AArch64, "msr cntv_cval_el0, $0\n\tisb", "r,~{memory}")] public static extern void WriteVirtualCompare(ulong value);
    /// <summary>CNTV_CTL_EL0: ENABLE (bit 0), IMASK (bit 1: its interrupt masked), ISTATUS (bit 2: it's fired).</summary>
    [InlineAssembly(AArch64, "mrs $0, cntv_ctl_el0", "=r,~{memory}")] public static extern ulong ReadVirtualControl();
    [InlineAssembly(AArch64, "msr cntv_ctl_el0, $0\n\tisb", "r,~{memory}")] public static extern void WriteVirtualControl(ulong value);
}
