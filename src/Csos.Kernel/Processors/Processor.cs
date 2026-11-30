using System.Collections.Generic;
using Csos.Hardware;
using Csos.Runtime;
using static Csos.Hardware.Architecture;
using X64Registers = Csos.Hardware.X64.SystemRegisters;

namespace Csos.Kernel.Processors;

#pragma warning disable CS0626 // extern without DllImport: csosc emits these inline

/// <summary>
/// A processor the kernel runs on, with its block of processor statics ([ProcessorStatic]
/// fields, each processor's own), which its thread pointer register points at: GS's base on
/// x86-64, x18 on AArch64, tp on RISC-V.
/// </summary>
/// <remarks>
/// The register stays the processor's whatever thread runs: threads are switched without it, and
/// leaving a trap doesn't restore it from the trap's frame (a thread preempted on one processor
/// may be resumed on another).
/// </remarks>
internal sealed unsafe class Processor
{
    [ProcessorStatic] private static Processor s_current;

    // Created with the boot processor's object: StartBoot comes before the heap, so the class has no static constructor.
    private static List<Processor> s_all;

    private Processor(int id, void* block)
    {
        Id = id;
        Block = block;
    }

    /// <summary>The processor running this: its object is in its own block.</summary>
    public static Processor Current => s_current;

    /// <summary>Every processor the kernel runs on, by Id.</summary>
    public static IReadOnlyList<Processor> All => s_all;

    /// <summary>Its number: 0 for the one the kernel booted on, then in the order they're started.</summary>
    public int Id { get; }

    /// <summary>Its block of processor statics (ProcessorStatics.On reaches a field's copy in it).</summary>
    public void* Block { get; }

    /// <summary>
    /// Points the boot processor's register at its block, csosc's boot block, which is ready to
    /// use: from now on, processor statics work. Before anything uses one; it allocates nothing.
    /// </summary>
    public static void StartBoot() => SetBlock(ProcessorStatics.BootBlock);

    /// <summary>Gives the boot processor its Processor, once the heap is up.</summary>
    public static void InitializeBoot()
    {
        var boot = new Processor(0, ProcessorStatics.BootBlock);
        s_all = new List<Processor> { boot };
        s_current = boot;
        // Written and read back through the register: is it pointing at the block?
        if (Current != boot || ProcessorStatics.On(ProcessorStatics.BootBlock, ref s_current) != boot)
            Panic.Halt("processors: the boot processor's register doesn't point at its processor statics");
    }

    /// <summary>For the collector: marks what every processor's processor statics refer to.</summary>
    public static void ScanProcessorStatics()
    {
        if (s_all == null)
        {
            GC.ScanProcessorStatics(ProcessorStatics.BootBlock);
            return;
        }
        foreach (var processor in s_all)
            GC.ScanProcessorStatics(processor.Block);
    }

    public override string ToString() => $"processor {Id}";

    /// <summary>Points this processor's thread pointer register at the block.</summary>
    private static void SetBlock(void* block)
    {
        if (Arch.IsX86_64)
            X64Registers.WriteMsr(GsBase, (ulong)block);
        else
            SetThreadPointer(block);
    }

    /// <summary>IA32_GS_BASE: GS's base (wrgsbase would need CR4.FSGSBASE).</summary>
    private const uint GsBase = 0xC000_0101;

    [InlineAssembly(AArch64, "mov x18, $0", "r,~{memory}")]
    [InlineAssembly(RiscV64, "mv tp, $0", "r,~{memory}")]
    private static extern void SetThreadPointer(void* block);
}
