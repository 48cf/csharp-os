using Csos.Kernel.Interrupts;
using System;
using System.Runtime.InteropServices;
using Csos.Hardware;
using Csos.Kernel.Boot;
using Csos.Kernel.Memory;
using Csos.Kernel.Threading;
using Csos.Runtime;
using ArmRegisters = Csos.Hardware.Arm64.SystemRegisters;

namespace Csos.Kernel.Traps;

/// <summary>What an AArch64 exception was: the vector table's entry it came through.</summary>
internal enum ExceptionKind
{
    /// <summary>Caused by an instruction: an abort, a brk, an undefined instruction... ESR says which.</summary>
    Synchronous = 0,
    Irq = 1,
    /// <summary>
    /// A fast interrupt: an interrupt like an IRQ, which some machines use for some sources (a
    /// GICv3's Group 0; on Apple's, the timers and the fast IPIs).
    /// </summary>
    Fiq = 2,
    /// <summary>An asynchronous abort (an error a device or the memory system reported).</summary>
    SError = 3,
}

/// <summary>31 general registers' worth of room: x0 to x30.</summary>
[StructLayout(LayoutKind.Sequential, Size = 31 * 8)]
internal struct GeneralRegisters
{
    private ulong _first;
}

/// <summary>
/// The interrupted code's state, as platform/aarch64/vectors.S saves it: what an exception
/// handler gets, and may change (ELR and SPSR, and the registers but sp, are what the code
/// resumes with). Its FP/SIMD registers follow it, but aren't here.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct ExceptionFrame
{
    public GeneralRegisters X;
    public ulong Sp;
    /// <summary>Where the interrupted code was: the instruction that caused a synchronous exception, or the next one to run.</summary>
    public ulong Elr;
    public ulong Spsr;
    /// <summary>The syndrome: what caused a synchronous exception or SError (its class in bits 26 to 31).</summary>
    public ulong Esr;
    /// <summary>The faulting address, for aborts.</summary>
    public ulong Far;
    /// <summary>The ExceptionKind, and bit 2 (OnExceptionStack) if it was taken on the exception stack already.</summary>
    public ulong KindAndStack;
    private ulong _padding;

    public const ulong OnExceptionStack = 4;

    public ExceptionKind Kind => (ExceptionKind)(KindAndStack & 3);

    public static ulong* Registers(ExceptionFrame* frame) => (ulong*)&frame->X;
}

/// <summary>
/// The interrupt controller AArch64's IRQs and FIQs come from, which says which of its lines
/// interrupted, and raises its pin. (In the interrupt: it mustn't allocate.)
/// </summary>
internal interface IArmInterruptController
{
    /// <summary>Takes the IRQ that came in: acknowledges it, and raises its pin. False if there was none.</summary>
    bool HandleIrq();

    /// <summary>Takes the FIQ that came in, as HandleIrq does. False if it wasn't the controller's.</summary>
    bool HandleFiq();
}

/// <summary>Handles a synchronous exception, such as a breakpoint. It mustn't allocate.</summary>
internal unsafe delegate void ExceptionHandler(ExceptionFrame* frame);

/// <summary>
/// AArch64's exceptions: the vector table (platform/aarch64/vectors.S), and dispatching what
/// comes through it. A synchronous exception nothing handles, or an SError, stops the kernel with
/// a description, the registers and a backtrace.
/// </summary>
internal static unsafe class ExceptionVectors
{
    // Exception classes (ESR's bits 26 to 31) the kernel tells apart.
    private const uint ClassUnknown = 0x00, ClassFpTrapped = 0x07, ClassIllegalState = 0x0E;
    private const uint ClassInstructionAbort = 0x21, ClassPcAlignment = 0x22, ClassDataAbort = 0x25;
    private const uint ClassSpAlignment = 0x26, ClassSError = 0x2F, ClassBrk = 0x3C;

    /// <summary>The immediate llvm.trap's brk has: where compiled code traps (Environment.FailFast, unreachable code).</summary>
    private const uint TrapImmediate = 1;

    private static ulong s_stackGuard;

    [DllImport("*", EntryPoint = "csos_exception_vector_table")]
    private static extern ulong VectorTable();

    /// <summary>How many FIQs in a row nobody claims before the kernel gives up: there's no masking a source nobody knows.</summary>
    private const int UnclaimedFiqLimit = 1000;

    private static int s_unclaimedFiqs;

    /// <summary>Where IRQs and FIQs go: the machine's interrupt controller (until there's one, they stay masked).</summary>
    public static IArmInterruptController InterruptController { get; set; }

    /// <summary>Has brk #0 (Cpu.Breakpoint) call this, then go on after the brk; null: a breakpoint stops the kernel.</summary>
    public static ExceptionHandler BreakpointHandler { get; set; }

    /// <summary>Points VBAR_EL1 at the vector table. The image's stack guard page tells a stack overflow from other faults.</summary>
    public static void Initialize(KernelImage* image)
    {
        s_stackGuard = image->StackBottom;
        InitializeProcessor();
    }

    /// <summary>Points this processor's VBAR_EL1 at the vector table: the boot processor's Initialize does, then each other as it starts.</summary>
    public static void InitializeProcessor() => ArmRegisters.WriteVbar(VectorTable());

    /// <summary>Where vectors.S sends every exception. At the end of an IRQ or FIQ, the scheduler may switch threads.</summary>
    [UnmanagedCallersOnly(EntryPoint = "csos_exception_dispatch")]
    private static void Dispatch(ExceptionFrame* frame)
    {
        if (!Arch.IsAArch64)
            return;
        Handle(frame);
        if (frame->Kind is ExceptionKind.Irq or ExceptionKind.Fiq)
            Scheduler.OnInterruptEnd();
    }

    private static void Handle(ExceptionFrame* frame)
    {
        using var noAllocation = InterruptState.EnterHandler();
        if ((frame->KindAndStack & ExceptionFrame.OnExceptionStack) != 0)
        {
            Log.Write("csos: panic: an exception in an exception handler\n");
            Fault(frame);
        }
        switch (frame->Kind)
        {
            case ExceptionKind.Synchronous:
                Synchronous(frame);
                break;
            case ExceptionKind.Irq when InterruptController != null:
                InterruptController.HandleIrq();
                break;
            case ExceptionKind.Fiq when InterruptController != null:
                Fiq(frame);
                break;
            default:
                Fault(frame);
                break;
        }
    }

    /// <summary>
    /// An FIQ: an interrupt like an IRQ, from wherever the machine sends them (a GICv3's Group 0;
    /// on Apple's machines, the timers and the fast IPIs). One nobody claims is just over, unless
    /// they keep coming.
    /// </summary>
    private static void Fiq(ExceptionFrame* frame)
    {
        if (InterruptController.HandleFiq())
        {
            s_unclaimedFiqs = 0;
        }
        else if (++s_unclaimedFiqs == UnclaimedFiqLimit)
        {
            Log.Write("csos: panic: FIQs keep coming, and nothing says where from\n");
            Fault(frame);
        }
    }

    private static void Synchronous(ExceptionFrame* frame)
    {
        uint exceptionClass = (uint)(frame->Esr >> 26) & 0x3F;
        if (exceptionClass == ClassBrk && (frame->Esr & 0xFFFF) == 0 && BreakpointHandler is { } handler)
        {
            try
            {
                handler(frame);
            }
            catch (Exception)
            {
                Log.Write("csos: panic: an exception escaped the breakpoint handler\n");
                Panic.Stop();
            }
            // The exception returns to the brk itself: go on after it.
            frame->Elr += 4;
            return;
        }
        Fault(frame);
    }

    /// <summary>An exception nothing handles: describes it, prints the registers and a backtrace, and stops.</summary>
    private static void Fault(ExceptionFrame* frame)
    {
        uint exceptionClass = (uint)(frame->Esr >> 26) & 0x3F;
        Log.Write("csos: panic: ");
        Log.Write(frame->Kind switch
        {
            ExceptionKind.Synchronous => Describe(exceptionClass, frame),
            ExceptionKind.Irq => "an IRQ, with no interrupt controller to take it",
            ExceptionKind.Fiq => "an FIQ nobody takes",
            _ => "an SError (an asynchronous abort)",
        });
        Log.Write(" (ESR ");
        Log.WriteHex(frame->Esr);
        Log.Write(") at ");
        Log.WriteHex(frame->Elr);
        if (exceptionClass is ClassDataAbort or ClassInstructionAbort && frame->Kind == ExceptionKind.Synchronous)
            DescribeAbort(exceptionClass, frame);
        Log.Write('\n');
        WriteRegisters(frame);
        Backtrace.Write();
        Panic.Stop();
    }

    private static string Describe(uint exceptionClass, ExceptionFrame* frame) => exceptionClass switch
    {
        ClassUnknown => "an undefined instruction",
        ClassFpTrapped => "a floating-point instruction, with floating point off",
        ClassIllegalState => "an illegal execution state",
        ClassInstructionAbort => "an instruction abort",
        ClassPcAlignment => "a misaligned PC",
        ClassDataAbort when frame->Far - s_stackGuard < 4096 || KernelStacks.IsGuard(frame->Far) => "a data abort in the stack's guard page (a kernel stack overflow?)",
        ClassDataAbort => "a data abort",
        ClassSpAlignment => "a misaligned stack pointer",
        ClassSError => "an SError (an asynchronous abort)",
        ClassBrk when (frame->Esr & 0xFFFF) == TrapImmediate => "a trap (Environment.FailFast, or where nothing should get to)",
        ClassBrk => "a breakpoint",
        _ => "a CPU exception",
    };

    /// <summary>The faulting address, and what the fault status code says about the access.</summary>
    private static void DescribeAbort(uint exceptionClass, ExceptionFrame* frame)
    {
        // ISS: FnV (bit 10) says FAR isn't valid; WnR (bit 6), for data aborts, a write; the fault
        // status code is bits 0 to 5, and its last two bits the translation level.
        ulong iss = frame->Esr & 0x1FF_FFFF;
        if ((iss & (1 << 10)) == 0)
        {
            Log.Write(", address ");
            Log.WriteHex(frame->Far);
        }
        uint status = (uint)iss & 0x3F;
        Log.Write(status switch
        {
            >= 0x04 and <= 0x07 => ", page not present",
            >= 0x08 and <= 0x0B => ", access flag not set",
            >= 0x0C and <= 0x0F => ", protection violation",
            0x21 => ", misaligned",
            0x10 => ", external abort",
            _ => ", another kind of fault",
        });
        if (status is >= 0x04 and <= 0x0F)
        {
            Log.Write(" (level ");
            Log.WriteDecimal(status & 3);
            Log.Write(')');
        }
        if (exceptionClass == ClassDataAbort)
            Log.Write((iss & (1 << 6)) != 0 ? ", writing" : ", reading");
        else
            Log.Write(", fetching an instruction");
    }

    private static void WriteRegisters(ExceptionFrame* frame)
    {
        ulong* x = ExceptionFrame.Registers(frame);
        for (int i = 0; i < 31; i++)
        {
            Log.Write(i % 4 == 0 ? "csos:   x" : " x");
            Log.WriteDecimal((ulong)i);
            Log.Write(i < 10 ? "  " : " ");
            Log.WriteHex(x[i]);
            if (i % 4 == 3)
                Log.Write('\n');
        }
        Log.Write(" sp  ");
        Log.WriteHex(frame->Sp);
        Log.Write("\ncsos:   spsr ");
        Log.WriteHex(frame->Spsr);
        Log.Write(" far ");
        Log.WriteHex(frame->Far);
        Log.Write(" el ");
        Log.WriteDecimal(ArmRegisters.ReadCurrentEl());
        Log.Write('\n');
    }
}
