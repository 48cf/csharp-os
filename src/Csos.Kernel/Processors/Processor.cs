using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using Csos.Hardware;
using Csos.Kernel.Boot;
using Csos.Kernel.Drivers;
using Csos.Kernel.Interrupts;
using Csos.Kernel.Memory;
using Csos.Kernel.Tasks;
using Csos.Kernel.Threading;
using Csos.Kernel.Traps;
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

    private Processor(int id, void* block, ulong hardwareId)
    {
        Id = id;
        Block = block;
        HardwareId = hardwareId;
    }

    /// <summary>The ID the hardware knows it by: its local APIC ID, MPIDR (affinity fields) or hart ID.</summary>
    public ulong HardwareId { get; }

    /// <summary>Whether it's running the kernel: it's set itself up, after being started.</summary>
    public bool IsStarted => Volatile.Read(ref _started);

    // Set by the processor once it's set itself up (read by the one starting it); and once it
    // runs threads (with its timer ticking, and interrupted when one's ready for it).
    private bool _started;
    private bool _scheduling;

    /// <summary>
    /// Whether it runs threads: the boot processor does, and each other once it's started, if
    /// processors can interrupt each other (to stop for collections, and to wake idle ones).
    /// </summary>
    public bool IsScheduling => Volatile.Read(ref _scheduling);

    // The thread what it runs on is, once it's started: its idle thread.
    private KernelThread _idle;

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
        var mp = Limine.Mp;
        var boot = new Processor(0, ProcessorStatics.BootBlock, mp != null ? mp->BootHardwareId : 0) { _started = true, _scheduling = true };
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

    // ---- Starting the others ----

    /// <summary>How big each processor's kernel stack (what it runs on, its idle thread) and trap stack are.</summary>
    private const ulong StackSize = 64 * 1024, TrapStackSize = 32 * 1024;

    /// <summary>What a processor being started is given (in a frame of its own): StartOne writes it, Enter and Run read it.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct Startup
    {
        public void* Block;
        public ulong PageTables;
        public ulong StackTop;
        /// <summary>SP_EL1's or sscratch's: where traps switch to (none on x86-64).</summary>
        public ulong TrapStackTop;
        /// <summary>On x86-64: its GDT and TSS, and its interrupts' own stacks.</summary>
        public void* Gdt;
        public ulong DoubleFaultStackTop, NmiStackTop, MachineCheckStackTop;
        public int Id;
    }

    /// <summary>
    /// Starts every other processor the bootloader parked, one at a time, each waiting for the
    /// last to report in (or not, in a second). Each sets itself up, then waits, idle: running
    /// threads on several processors needs them to stop for collections, which they can't yet.
    /// Interrupts must be on: waiting for one counts ticks.
    /// </summary>
    public static void StartOthers()
    {
        var mp = Limine.Mp;
        if (mp == null)
        {
            Log.WriteLine("csos: processors: the bootloader didn't start the others (no MP response)");
            return;
        }
        for (ulong i = 0; i < mp->Count; i++)
        {
            void* info = mp->Processor(i);
            ulong hardwareId = MpResponse.HardwareId(info);
            if (hardwareId == mp->BootHardwareId)
                continue;
            var processor = StartOne(info, hardwareId);
            ulong deadline = Clock.Now + Clock.FromMilliseconds(1000);
            while (!processor.IsStarted && Clock.Now < deadline)
                Cpu.Pause();
            if (!processor.IsStarted)
                Log.WriteLine($"csos: processors: {processor} (hardware ID {hardwareId:x}) didn't start");
        }
        int started = 0;
        foreach (var processor in s_all)
            started += processor.IsStarted ? 1 : 0;
        Log.WriteLine($"csos: processors: {started} of {mp->Count} running");
        PingOthers();
    }

    /// <summary>Checks each other processor answers an inter-processor interrupt (in 100 ms), stopping the kernel if one doesn't.</summary>
    private static void PingOthers()
    {
        if (!InterProcessorInterrupts.Available)
        {
            Log.WriteLine("csos: processors: they can't interrupt each other (no local APICs), so the others stay idle");
            return;
        }
        foreach (var processor in s_all)
        {
            if (processor == Current || !processor.IsStarted)
                continue;
            int answered = InterProcessorInterrupts.PingsAnswered(processor);
            InterProcessorInterrupts.Send(processor, ProcessorRequest.Ping);
            ulong deadline = Clock.Now + Clock.FromMilliseconds(100);
            while (InterProcessorInterrupts.PingsAnswered(processor) == answered && Clock.Now < deadline)
                Cpu.Pause();
            if (InterProcessorInterrupts.PingsAnswered(processor) == answered)
                Panic.Halt($"processors: {processor} didn't answer an inter-processor interrupt");
        }
        Log.WriteLine("csos: processors: each answers inter-processor interrupts");

        // From now on a collection stops them: check it can.
        CollectionPause.Initialize();
        GC.Collect();
        Log.WriteLine("csos: processors: they stop while one collects garbage");
    }

    /// <summary>Gives a parked processor its block, stacks and Startup, and sends it to Enter.</summary>
    private static Processor StartOne(void* info, ulong hardwareId)
    {
        void* block = Frame();
        ProcessorStatics.Initialize(block);
        var processor = new Processor(s_all.Count, block, hardwareId);
        s_all.Add(processor);

        var startup = (Startup*)Frame();
        startup->Block = block;
        startup->PageTables = KernelAddressSpace.Root;
        startup->StackTop = KernelStacks.Allocate(StackSize);
        startup->Id = processor.Id;
        processor._idle = Scheduler.CreateIdleThread($"idle {processor.Id}", startup->StackTop);
        if (Arch.IsX86_64)
        {
            startup->Gdt = Frame();
            startup->DoubleFaultStackTop = KernelStacks.Allocate(Gdt.InterruptStackSize);
            startup->NmiStackTop = KernelStacks.Allocate(Gdt.InterruptStackSize);
            startup->MachineCheckStackTop = KernelStacks.Allocate(Gdt.InterruptStackSize);
        }
        else
        {
            startup->TrapStackTop = KernelStacks.Allocate(TrapStackSize);
        }
        MpResponse.Start(info, (void*)(delegate* unmanaged<void*, void>)&Enter, startup);
        return processor;
    }

    /// <summary>A zeroed frame, through the direct map: for what a processor keeps for good.</summary>
    private static void* Frame()
    {
        ulong frame = PhysicalMemory.AllocateZeroedFrame();
        if (frame == 0)
            throw new OutOfMemoryException();
        return PhysicalMemory.ToVirtual(frame);
    }

    /// <summary>
    /// Where a started processor comes in, from the bootloader: on its stack, with its page
    /// tables, and floating point off (so this is compiled without it, as Program.Start is). Turns
    /// it on, points the register at the processor's block, switches to the kernel's page tables
    /// (its stack is the bootloader's, in the direct map, which they map too) and then to its own
    /// stacks, and goes on in Run.
    /// </summary>
    [UnmanagedCallersOnly]
    [TargetFeatures(X86_64, "-mmx,-sse,-sse2")]
    [TargetFeatures(AArch64, "-neon,-fp-armv8")]
    private static void Enter(void* info)
    {
        Program.EnableFloatingPoint();
        var startup = (Startup*)MpResponse.Argument(info);
        SetBlock(startup->Block);
        Paging.InitializeCpu();
        Paging.Activate(startup->PageTables);
        Program.SwitchStacksAndJump(startup->TrapStackTop, startup->StackTop, (void*)(delegate* unmanaged<Startup*, void>)&Run, startup);
    }

    /// <summary>
    /// On the processor's own stacks: sets up its traps, joins the scheduler (what runs here is its
    /// idle thread), and waits. It mustn't allocate: a collection it started couldn't stop the
    /// other processors, whose stacks it would then miss.
    /// </summary>
    [UnmanagedCallersOnly]
    private static void Run(Startup* startup)
    {
        if (Arch.IsX86_64)
        {
            Gdt.InitializeProcessor(startup->Gdt, startup->DoubleFaultStackTop, startup->NmiStackTop, startup->MachineCheckStackTop);
            Idt.LoadOnThisProcessor();
        }
        else if (Arch.IsAArch64)
        {
            ExceptionVectors.InitializeProcessor();
        }
        else
        {
            TrapVectors.InitializeProcessor();
        }
        var processor = s_all[startup->Id];
        s_current = processor;
        Scheduler.StartProcessor(processor._idle);
        if (InterProcessorInterrupts.Available)
        {
            if (Arch.IsX86_64)
            {
                Lapic.InitializeProcessor();
                PcClock.StartProcessor();
            }
            else if (Arch.IsAArch64)
            {
                Program.Gic.InitializeProcessor();
                ArmTimerClock.StartProcessor();
            }
            else
            {
                SbiTimerClock.StartProcessor();
            }
            InterProcessorInterrupts.InitializeProcessor();
        }
        Log.Write("csos: processors: processor ");
        Log.WriteDecimal((ulong)processor.Id);
        Log.Write(" started, hardware ID ");
        Log.WriteHex(processor.HardwareId);
        Log.Write('\n');
        Volatile.Write(ref processor._started, true);

        // This is its idle thread now: the scheduler switches from it to threads ready to run, at
        // its timer's ticks and when interrupted to. Without inter-processor interrupts, it can't
        // be stopped for collections, so it runs nothing, and waits with interrupts off.
        if (InterProcessorInterrupts.Available)
        {
            Volatile.Write(ref processor._scheduling, true);
            Cpu.EnableInterrupts();
        }
        while (true)
            Cpu.Halt();
    }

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
