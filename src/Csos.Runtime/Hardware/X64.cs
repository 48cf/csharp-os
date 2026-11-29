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

public static class Cpu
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
}
