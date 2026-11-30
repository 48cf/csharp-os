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

    /// <summary>VBAR_EL1: the exception vector table (2 KiB aligned).</summary>
    [InlineAssembly(AArch64, "msr vbar_el1, $0\n\tisb", "r,~{memory}")] public static extern void WriteVbar(ulong address);

    /// <summary>CurrentEL: the exception level running; 1: EL1; 2: EL2, under VHE.</summary>
    public static ulong ReadCurrentEl()
    {
        [InlineAssembly(AArch64, "mrs $0, CurrentEL", "=r")] static extern ulong ReadCurrentEl();
        return (ReadCurrentEl() >> 2) & 0x3;
    }

    /// <summary>isb: what follows sees the effect of system register writes before it.</summary>
    [InlineAssembly(AArch64, "isb", "~{memory}")] public static extern void InstructionBarrier();
}
