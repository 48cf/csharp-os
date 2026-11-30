using System.Runtime.CompilerServices;

namespace Csos.Hardware.X64;

// x86-64 instructions, as csosc intrinsics: each call becomes the instruction itself.
#pragma warning disable CS0626 // extern without DllImport: csosc implements these

/// <summary>The I/O port space (in and out instructions).</summary>
public static class Port
{
    [Intrinsic] public static extern byte In8(ushort port);
    [Intrinsic] public static extern ushort In16(ushort port);
    [Intrinsic] public static extern uint In32(ushort port);
    [Intrinsic] public static extern void Out8(ushort port, byte value);
    [Intrinsic] public static extern void Out16(ushort port, ushort value);
    [Intrinsic] public static extern void Out32(ushort port, uint value);
}

public static unsafe class Cpu
{
    /// <summary>hlt: waits for the next interrupt.</summary>
    [Intrinsic] public static extern void Halt();
    /// <summary>cli</summary>
    [Intrinsic] public static extern void DisableInterrupts();
    /// <summary>sti</summary>
    [Intrinsic] public static extern void EnableInterrupts();
    /// <summary>pause: a hint inside spin loops.</summary>
    [Intrinsic] public static extern void Pause();

    [Intrinsic] public static extern ulong ReadCr0();
    [Intrinsic] public static extern ulong ReadCr2();
    [Intrinsic] public static extern ulong ReadCr3();
    [Intrinsic] public static extern ulong ReadCr4();
    [Intrinsic] public static extern void WriteCr0(ulong value);
    [Intrinsic] public static extern void WriteCr3(ulong value);
    [Intrinsic] public static extern void WriteCr4(ulong value);

    /// <summary>rdmsr: reads a model-specific register.</summary>
    [Intrinsic] public static extern ulong ReadMsr(uint msr);
    /// <summary>wrmsr: writes a model-specific register.</summary>
    [Intrinsic] public static extern void WriteMsr(uint msr, ulong value);
    /// <summary>invlpg: drops the TLB's entry for the page holding the address.</summary>
    [Intrinsic] public static extern void InvalidatePage(ulong address);
    /// <summary>lidt: loads the interrupt descriptor table register from the 10 bytes at the address (limit, then base).</summary>
    [Intrinsic] public static extern void LoadIdt(void* descriptor);
    /// <summary>ltr: loads the task register with the TSS's selector.</summary>
    [Intrinsic] public static extern void LoadTaskRegister(ushort selector);
    /// <summary>int3: raises a breakpoint exception (vector 3).</summary>
    [Intrinsic] public static extern void Breakpoint();
    /// <summary>pushfq: RFLAGS (bit 9, IF: whether interrupts are enabled).</summary>
    [Intrinsic] public static extern ulong ReadFlags();
}

/// <summary>
/// Saving and restoring a function's registers, for the unwinder. The registers are an array
/// indexed by DWARF register number: rax 0, rdx 1, rcx 2, rbx 3, rsi 4, rdi 5, rbp 6, rsp 7, r8
/// to r15 8 to 15, and 16 for the return address (where the code is).
/// </summary>
public static unsafe class Context
{
    /// <summary>
    /// Saves the registers calls preserve (rbx, rbp, rsp, r12 to r15) and the address just after
    /// this instruction, as 16: the calling function's state at this point.
    /// </summary>
    [Intrinsic] public static extern void Save(ulong* registers);

    /// <summary>
    /// Loads rax, rdx, the registers calls preserve and rsp from the array, then jumps to the
    /// address at 16. Doesn't return.
    /// </summary>
    [Intrinsic] public static extern void Resume(ulong* registers);
}
