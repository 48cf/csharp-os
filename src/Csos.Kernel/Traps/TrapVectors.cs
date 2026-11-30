using Csos.Kernel.Interrupts;
using System.Runtime.InteropServices;
using Csos.Hardware;
using Csos.Hardware.RiscV;
using Csos.Kernel.Boot;
using Csos.Kernel.Memory;
using Csos.Kernel.Threading;
using Csos.Runtime;

namespace Csos.Kernel.Traps;

/// <summary>32 general registers' worth of room: x0 to x31.</summary>
[StructLayout(LayoutKind.Sequential, Size = 32 * 8)]
internal struct RiscVRegisters
{
    private ulong _first;
}

/// <summary>
/// The interrupted code's state, as platform/riscv64/traps.S saves it: what a trap handler gets,
/// and may change (sepc, sstatus, and the registers but sp, are what the code resumes with). Its
/// FP registers follow it, but aren't here.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct TrapFrame
{
    /// <summary>x0 to x31 (x0's slot unused; x2's is the interrupted code's sp).</summary>
    public RiscVRegisters X;
    /// <summary>Where the interrupted code was: the instruction that caused an exception, or the next one to run.</summary>
    public ulong Sepc;
    public ulong Sstatus;
    /// <summary>Why the trap was taken: an interrupt (bit 63) and its cause, or an exception's.</summary>
    public ulong Scause;
    /// <summary>The faulting address (for page faults and misaligned accesses), or the instruction (for an illegal one).</summary>
    public ulong Stval;
    /// <summary>Where the frame is: one of the Stack* constants.</summary>
    public ulong Stack;
    private ulong _padding;

    /// <summary>An exception, taken from a thread's stack onto the trap stack.</summary>
    public const ulong StackException = 0;
    /// <summary>A trap taken while handling an exception, on the trap stack already.</summary>
    public const ulong StackNested = 1;
    /// <summary>An interrupt, whose frame is on the interrupted thread's stack.</summary>
    public const ulong StackInterrupt = 2;

    public static ulong* Registers(TrapFrame* frame) => (ulong*)&frame->X;
}

/// <summary>
/// The driver of a RISC-V hart's local interrupts (the device tree's riscv,cpu-intc): what each
/// interrupt trap's cause is the pin of. (In the interrupt: it mustn't allocate.)
/// </summary>
internal interface IRiscVInterruptController
{
    /// <summary>Takes the interrupt with the cause (1: software, 5: timer, 9: external): raises its pin.</summary>
    void HandleInterrupt(int cause);
}

/// <summary>
/// RISC-V's traps: the trap vector (platform/riscv64/traps.S, stvec), and dispatching what comes
/// through it: interrupts to the hart's local interrupt controller; an exception stops the kernel
/// with a description, the registers and a backtrace.
/// </summary>
internal static unsafe class TrapVectors
{
    private const ulong InterruptBit = 1UL << 63;

    // Exception causes the kernel tells apart.
    private const ulong CauseIllegalInstruction = 2, CauseBreakpoint = 3;
    private const ulong CauseInstructionPageFault = 12, CauseLoadPageFault = 13, CauseStorePageFault = 15;

    private static ulong s_stackGuard;

    [DllImport("*", EntryPoint = "csos_trap_vector")]
    private static extern ulong TrapVector();

    /// <summary>Where interrupts go: the hart's local interrupt controller (until there's one, interrupts stay off).</summary>
    public static IRiscVInterruptController InterruptController { get; set; }

    /// <summary>Points stvec at the trap vector. The image's stack guard page tells a stack overflow from other faults.</summary>
    public static void Initialize(KernelImage* image)
    {
        s_stackGuard = image->StackBottom;
        InitializeProcessor();
    }

    /// <summary>Points this hart's stvec at the trap vector: the boot hart's Initialize does, then each other as it starts.</summary>
    public static void InitializeProcessor() => Supervisor.WriteTrapVector(TrapVector());

    /// <summary>Where traps.S sends every trap. At the end of an interrupt, the scheduler may switch threads.</summary>
    [UnmanagedCallersOnly(EntryPoint = "csos_trap_dispatch")]
    private static void Dispatch(TrapFrame* frame)
    {
        if (!Arch.IsRiscV64)
            return;
        if (frame->Stack == TrapFrame.StackInterrupt && InterruptController != null)
        {
            using (InterruptState.EnterHandler())
                InterruptController.HandleInterrupt((int)(frame->Scause & 0x3F));
            Scheduler.OnInterruptEnd();
            return;
        }
        using var noAllocation = InterruptState.EnterHandler();
        if (frame->Stack == TrapFrame.StackNested)
            Log.Write("csos: panic: a trap in a trap handler\n");
        Fault(frame);
    }

    /// <summary>A trap nothing handles: describes it, prints the registers and a backtrace, and stops.</summary>
    private static void Fault(TrapFrame* frame)
    {
        ulong cause = frame->Scause & ~InterruptBit;
        bool interrupt = (frame->Scause & InterruptBit) != 0;
        Log.Write("csos: panic: ");
        Log.Write(interrupt ? "an interrupt nothing takes" : Describe(cause, frame));
        Log.Write(" (scause ");
        Log.WriteHex(frame->Scause);
        Log.Write(") at ");
        Log.WriteHex(frame->Sepc);
        if (!interrupt && cause is CauseInstructionPageFault or CauseLoadPageFault or CauseStorePageFault or 0 or 4 or 6)
        {
            Log.Write(", address ");
            Log.WriteHex(frame->Stval);
        }
        Log.Write('\n');
        WriteRegisters(frame);
        Backtrace.Write();
        Panic.Stop();
    }

    private static string Describe(ulong cause, TrapFrame* frame) => cause switch
    {
        0 => "a misaligned instruction fetch",
        1 => "an instruction access fault",
        CauseIllegalInstruction => "an illegal instruction (a trap: Environment.FailFast, or where nothing should get to?)",
        CauseBreakpoint => "a breakpoint",
        4 => "a misaligned load",
        5 => "a load access fault",
        6 => "a misaligned store",
        7 => "a store access fault",
        9 => "an environment call from S-mode",
        CauseInstructionPageFault => "an instruction page fault",
        CauseLoadPageFault or CauseStorePageFault when frame->Stval - s_stackGuard < 4096 || KernelStacks.IsGuard(frame->Stval) => "a page fault in the stack's guard page (a kernel stack overflow?)",
        CauseLoadPageFault => "a page fault, reading",
        CauseStorePageFault => "a page fault, writing",
        _ => "an exception",
    };

    /// <summary>Register x's ABI name (a switch, not an array: nothing in a trap may allocate, even a static initializer).</summary>
    private static string Name(int x) => x switch
    {
        1 => "ra", 2 => "sp", 3 => "gp", 4 => "tp", 5 => "t0", 6 => "t1", 7 => "t2", 8 => "s0", 9 => "s1",
        10 => "a0", 11 => "a1", 12 => "a2", 13 => "a3", 14 => "a4", 15 => "a5", 16 => "a6", 17 => "a7",
        18 => "s2", 19 => "s3", 20 => "s4", 21 => "s5", 22 => "s6", 23 => "s7", 24 => "s8", 25 => "s9",
        26 => "s10", 27 => "s11", 28 => "t3", 29 => "t4", 30 => "t5", 31 => "t6",
        _ => "zero",
    };

    private static void WriteRegisters(TrapFrame* frame)
    {
        ulong* x = TrapFrame.Registers(frame);
        for (int i = 1; i < 32; i++)
        {
            Log.Write((i - 1) % 4 == 0 ? "csos:   " : " ");
            string name = Name(i);
            Log.Write(name);
            Log.Write(name.Length == 2 ? "  " : " ");
            Log.WriteHex(x[i]);
            if ((i - 1) % 4 == 3)
                Log.Write('\n');
        }
        Log.Write("\ncsos:   sstatus ");
        Log.WriteHex(frame->Sstatus);
        Log.Write(" stval ");
        Log.WriteHex(frame->Stval);
        Log.Write('\n');
    }
}
