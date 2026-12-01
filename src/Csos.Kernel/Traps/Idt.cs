using System;
using System.Runtime.InteropServices;
using Csos.Hardware;
using Csos.Hardware.X64;
using Csos.Kernel.Interrupts;
using Csos.Kernel.Startup;
using Csos.Kernel.Threading;
using Csos.Runtime;
using static Csos.Hardware.Architecture;

namespace Csos.Kernel.Traps;

/// <summary>
/// The interrupted code's registers, as platform/x86_64/interrupts.S saves them: what an
/// interrupt handler gets, and may change (the code resumes with them).
/// </summary>
[StructLayout(LayoutKind.Sequential)]
internal struct InterruptFrame
{
    public ulong R15, R14, R13, R12, R11, R10, R9, R8, Rbp, Rdi, Rsi, Rdx, Rcx, Rbx, Rax;
    public ulong Vector, ErrorCode;
    public ulong Rip, Cs, Rflags, Rsp, Ss;
}

/// <summary>Handles an interrupt. It mustn't allocate: it may have interrupted an allocation.</summary>
internal unsafe delegate void InterruptHandler(InterruptFrame* frame);

/// <summary>
/// The interrupt descriptor table, and dispatching interrupts to handlers. Every vector goes
/// through the same path: its stub saves the interrupted code's state and calls Dispatch, which
/// calls the vector's handler. A CPU exception (vectors 0 to 31) without one stops the kernel,
/// with a description and a backtrace.
/// </summary>
internal static unsafe class Idt
{
    [StructLayout(LayoutKind.Sequential, Size = 256 * 16)]
    private struct Table { private ulong _first; }

    private static Table s_table;
    private static InterruptHandler[] s_handlers;

    [DllImport("*", EntryPoint = "csos_interrupt_stub")]
    private static extern ulong Stub(int vector);

    /// <summary>Sets up the GDT and the IDT. Interrupts stay disabled; the heap must be up.</summary>
    [StartupTask(X86_64), Requires<HeapReady>, Provides<InterruptVectorsReady>]
    public static void Initialize()
    {
        Gdt.Initialize();
        s_handlers = new InterruptHandler[256];
        IrqVectors.Initialize();
        fixed (Table* table = &s_table)
        {
            ulong* entries = (ulong*)table;
            for (int vector = 0; vector < 256; vector++)
            {
                byte ist = vector switch
                {
                    8 => Gdt.DoubleFaultStack,
                    2 => Gdt.NmiStack,
                    18 => Gdt.MachineCheckStack,
                    _ => 0,
                };
                ulong stub = Stub(vector);
                // A 64-bit interrupt gate: present, ring 0, type 0xE (interrupts stay disabled in the handler).
                entries[vector * 2] = (stub & 0xFFFF) | ((ulong)Gdt.KernelCode << 16) | ((ulong)ist << 32) | (0x8EUL << 40) | (((stub >> 16) & 0xFFFF) << 48);
                entries[vector * 2 + 1] = stub >> 32;
            }
        }
        LoadOnThisProcessor();
    }

    /// <summary>Loads the IDT (one for every processor): the boot processor's Initialize does, then each other as it starts.</summary>
    public static void LoadOnThisProcessor()
    {
        fixed (Table* table = &s_table)
        {
            Gdt.Descriptor descriptor;
            descriptor.Limit = (ushort)(sizeof(Table) - 1);
            descriptor.Base = (ulong)table;
            SystemRegisters.LoadIdt(&descriptor);
        }
    }

    /// <summary>
    /// Has the vector's interrupts call the handler (null: none). No lock: storing a reference is
    /// one write, so an interrupt sees the old handler or the new one.
    /// </summary>
    public static void Register(int vector, InterruptHandler handler) => s_handlers[vector] = handler;

    /// <summary>
    /// Where platform/x86_64/interrupts.S's stubs send every vector. (AArch64's exceptions don't
    /// come here.) At the end of an interrupt (not an exception), the scheduler may switch threads.
    /// </summary>
    [UnmanagedCallersOnly(EntryPoint = "csos_interrupt_dispatch")]
    private static void Dispatch(InterruptFrame* frame)
    {
        if (!Arch.IsX86_64)
            return;
        Handle(frame);
        if (frame->Vector >= 32)
            Scheduler.OnInterruptEnd();
    }

    private static void Handle(InterruptFrame* frame)
    {
        using var noAllocation = InterruptState.EnterHandler();
        int vector = (int)frame->Vector;
        var handler = s_handlers[vector];
        if (IrqVectors.PinFor(vector) is { } pin)
        {
            // A device's: the pin calls its subscribers, and acknowledges it.
            pin.Raise();
        }
        else if (handler != null)
        {
            try
            {
                handler(frame);
            }
            catch (Exception)
            {
                Log.Write("csos: panic: an exception escaped the handler of interrupt ");
                Log.WriteDecimal((ulong)vector);
                Log.Write('\n');
                Panic.Stop();
            }
        }
        else if (vector < 32)
        {
            Fault(frame);
        }
    }

    /// <summary>A CPU exception nothing handles: describes it, prints a backtrace, and stops.</summary>
    private static void Fault(InterruptFrame* frame)
    {
        int vector = (int)frame->Vector;
        Log.Write("csos: panic: ");
        Log.Write(ExceptionName(vector));
        Log.Write(" (vector ");
        Log.WriteDecimal((ulong)vector);
        Log.Write(", error code ");
        Log.WriteHex(frame->ErrorCode);
        Log.Write(") at ");
        Log.WriteHex(frame->Rip);
        if (vector == 14)
        {
            // The page fault's address, and what the error code says about the access.
            Log.Write(", address ");
            Log.WriteHex(SystemRegisters.ReadCr2());
            Log.Write((frame->ErrorCode & 1) != 0 ? ", protection violation" : ", page not present");
            Log.Write((frame->ErrorCode & 2) != 0 ? ", writing" : ", reading");
            if ((frame->ErrorCode & 16) != 0)
                Log.Write(", fetching an instruction");
        }
        Log.Write('\n');
        WriteRegisters(frame);
        Backtrace.Write();
        Panic.Stop();
    }

    private static void WriteRegisters(InterruptFrame* frame)
    {
        Log.Write("csos:   rax ");
        Log.WriteHex(frame->Rax);
        Log.Write(" rbx ");
        Log.WriteHex(frame->Rbx);
        Log.Write(" rcx ");
        Log.WriteHex(frame->Rcx);
        Log.Write(" rdx ");
        Log.WriteHex(frame->Rdx);
        Log.Write("\ncsos:   rsi ");
        Log.WriteHex(frame->Rsi);
        Log.Write(" rdi ");
        Log.WriteHex(frame->Rdi);
        Log.Write(" rbp ");
        Log.WriteHex(frame->Rbp);
        Log.Write(" rsp ");
        Log.WriteHex(frame->Rsp);
        Log.Write("\ncsos:   r8  ");
        Log.WriteHex(frame->R8);
        Log.Write(" r9  ");
        Log.WriteHex(frame->R9);
        Log.Write(" r10 ");
        Log.WriteHex(frame->R10);
        Log.Write(" r11 ");
        Log.WriteHex(frame->R11);
        Log.Write("\ncsos:   r12 ");
        Log.WriteHex(frame->R12);
        Log.Write(" r13 ");
        Log.WriteHex(frame->R13);
        Log.Write(" r14 ");
        Log.WriteHex(frame->R14);
        Log.Write(" r15 ");
        Log.WriteHex(frame->R15);
        Log.Write("\ncsos:   rflags ");
        Log.WriteHex(frame->Rflags);
        Log.Write(" cs ");
        Log.WriteHex(frame->Cs);
        Log.Write(" ss ");
        Log.WriteHex(frame->Ss);
        Log.Write('\n');
    }

    private static string ExceptionName(int vector) => vector switch
    {
        0 => "divide error",
        1 => "debug exception",
        2 => "non-maskable interrupt",
        3 => "breakpoint",
        4 => "overflow",
        5 => "bound range exceeded",
        6 => "invalid opcode (Environment.FailFast, or a trap where nothing should get to)",
        7 => "device not available",
        8 => "double fault (a kernel stack overflow?)",
        10 => "invalid TSS",
        11 => "segment not present",
        12 => "stack-segment fault",
        13 => "general protection fault",
        14 => "page fault",
        16 => "x87 floating-point exception",
        17 => "alignment check",
        18 => "machine check",
        19 => "SIMD floating-point exception",
        21 => "control protection exception",
        _ => "CPU exception",
    };
}
