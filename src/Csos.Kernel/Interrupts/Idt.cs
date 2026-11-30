using System;
using System.Runtime.InteropServices;
using Csos.Hardware;
using Csos.Hardware.X64;
using Csos.Kernel.Drivers;
using Csos.Runtime;

namespace Csos.Kernel.Interrupts;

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

/// <summary>From Idt.DisableInterrupts: disposing it enables interrupts again if they were before.</summary>
internal readonly ref struct InterruptsDisabled
{
    private readonly bool _wereEnabled;

    internal InterruptsDisabled(bool wereEnabled) => _wereEnabled = wereEnabled;

    public void Dispose() => Idt.Restore(_wereEnabled);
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
    private static int s_depth;

    [DllImport("*", EntryPoint = "csos_interrupt_stub")]
    private static extern ulong Stub(int vector);

    /// <summary>Whether the code running is an interrupt handler.</summary>
    public static bool InHandler => s_depth > 0;

    /// <summary>Sets up the GDT and the IDT. Interrupts stay disabled; the heap must be up.</summary>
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
            Gdt.Descriptor descriptor;
            descriptor.Limit = (ushort)(sizeof(Table) - 1);
            descriptor.Base = (ulong)table;
            SystemRegisters.LoadIdt(&descriptor);
        }
        // No interrupt handler may see the heap mid-collection.
        GC.SetCollectionHooks(&Disable, &Restore);
    }

    /// <summary>Has the vector's interrupts call the handler (null: none).</summary>
    public static void Register(int vector, InterruptHandler handler)
    {
        using (DisableInterrupts())
            s_handlers[vector] = handler;
    }

    /// <summary>
    /// Disables interrupts until the guard is disposed, then enables them again if they were
    /// before: <c>using (Idt.DisableInterrupts()) { ... }</c>. A ref struct, so it can't be held
    /// across an await.
    /// </summary>
    public static InterruptsDisabled DisableInterrupts() => new(Disable());

    /// <summary>Disables interrupts; returns whether they were enabled, for Restore.</summary>
    public static bool Disable()
    {
        bool enabled = Cpu.InterruptsEnabled;
        Cpu.DisableInterrupts();
        return enabled;
    }

    /// <summary>Enables interrupts again if they were before Disable.</summary>
    public static void Restore(bool enabled)
    {
        if (enabled)
            Cpu.EnableInterrupts();
    }

    /// <summary>Where platform/x86_64/interrupts.S's stubs send every vector. (AArch64's exceptions don't come here.)</summary>
    [UnmanagedCallersOnly(EntryPoint = "csos_interrupt_dispatch")]
    private static void Dispatch(InterruptFrame* frame)
    {
        if (!Arch.IsX86_64)
            return;
        s_depth++;
        using var noAllocation = Heap.ForbidAllocation();
        int vector = (int)frame->Vector;
        var handler = s_handlers[vector];
        if (IrqVectors.PinFor(vector) is { } pin)
        {
            // A device's: the pin calls its subscribers, and acknowledges it.
            if (!pin.IsSpurious())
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
                Serial.Write("csos: panic: an exception escaped the handler of interrupt ");
                Serial.WriteDecimal((ulong)vector);
                Serial.Write('\n');
                Panic.Stop();
            }
        }
        else if (vector < 32)
        {
            Fault(frame);
        }
        s_depth--;
    }

    /// <summary>A CPU exception nothing handles: describes it, prints a backtrace, and stops.</summary>
    private static void Fault(InterruptFrame* frame)
    {
        int vector = (int)frame->Vector;
        Serial.Write("csos: panic: ");
        Serial.Write(ExceptionName(vector));
        Serial.Write(" (vector ");
        Serial.WriteDecimal((ulong)vector);
        Serial.Write(", error code ");
        Serial.WriteHex(frame->ErrorCode);
        Serial.Write(") at ");
        Serial.WriteHex(frame->Rip);
        if (vector == 14)
        {
            // The page fault's address, and what the error code says about the access.
            Serial.Write(", address ");
            Serial.WriteHex(SystemRegisters.ReadCr2());
            Serial.Write((frame->ErrorCode & 1) != 0 ? ", protection violation" : ", page not present");
            Serial.Write((frame->ErrorCode & 2) != 0 ? ", writing" : ", reading");
            if ((frame->ErrorCode & 16) != 0)
                Serial.Write(", fetching an instruction");
        }
        Serial.Write('\n');
        WriteRegisters(frame);
        Backtrace.Write();
        Panic.Stop();
    }

    private static void WriteRegisters(InterruptFrame* frame)
    {
        Serial.Write("csos:   rax ");
        Serial.WriteHex(frame->Rax);
        Serial.Write(" rbx ");
        Serial.WriteHex(frame->Rbx);
        Serial.Write(" rcx ");
        Serial.WriteHex(frame->Rcx);
        Serial.Write(" rdx ");
        Serial.WriteHex(frame->Rdx);
        Serial.Write("\ncsos:   rsi ");
        Serial.WriteHex(frame->Rsi);
        Serial.Write(" rdi ");
        Serial.WriteHex(frame->Rdi);
        Serial.Write(" rbp ");
        Serial.WriteHex(frame->Rbp);
        Serial.Write(" rsp ");
        Serial.WriteHex(frame->Rsp);
        Serial.Write("\ncsos:   r8  ");
        Serial.WriteHex(frame->R8);
        Serial.Write(" r9  ");
        Serial.WriteHex(frame->R9);
        Serial.Write(" r10 ");
        Serial.WriteHex(frame->R10);
        Serial.Write(" r11 ");
        Serial.WriteHex(frame->R11);
        Serial.Write("\ncsos:   r12 ");
        Serial.WriteHex(frame->R12);
        Serial.Write(" r13 ");
        Serial.WriteHex(frame->R13);
        Serial.Write(" r14 ");
        Serial.WriteHex(frame->R14);
        Serial.Write(" r15 ");
        Serial.WriteHex(frame->R15);
        Serial.Write("\ncsos:   rflags ");
        Serial.WriteHex(frame->Rflags);
        Serial.Write(" cs ");
        Serial.WriteHex(frame->Cs);
        Serial.Write(" ss ");
        Serial.WriteHex(frame->Ss);
        Serial.Write('\n');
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

/// <summary>Prints the return addresses of the stack's frames, with the unwinder; build/kernel.elf and addr2line tell which functions they're in.</summary>
internal static unsafe class Backtrace
{
    [DllImport("*", EntryPoint = "_Unwind_Backtrace")]
    private static extern int UnwindBacktrace(delegate* unmanaged<void*, void*, int> trace, void* argument);

    [DllImport("*", EntryPoint = "_Unwind_GetIP")]
    private static extern ulong GetIP(void* context);

    public static void Write()
    {
        int frames = 0;
        Serial.Write("csos: backtrace:");
        UnwindBacktrace(&Frame, &frames);
        Serial.Write('\n');
    }

    [UnmanagedCallersOnly]
    private static int Frame(void* context, void* argument)
    {
        int* frames = (int*)argument;
        Serial.Write(' ');
        Serial.WriteHex(GetIP(context));
        // Stop eventually, whatever the stack looks like.
        return ++*frames < 64 ? 0 : 1;
    }
}
