using System.Runtime.CompilerServices;

namespace System.Threading;

/// <summary>
/// Reads and writes the compiler may not remove, merge or reorder with other volatile accesses:
/// for memory something else changes (a device, an interrupt handler, the bootloader). csosc
/// compiles each to a volatile load or store.
/// </summary>
#pragma warning disable CS0626 // extern without DllImport: csosc implements these
public static class Volatile
{
    [Intrinsic] public static extern bool Read(ref bool location);
    [Intrinsic] public static extern byte Read(ref byte location);
    [Intrinsic] public static extern sbyte Read(ref sbyte location);
    [Intrinsic] public static extern short Read(ref short location);
    [Intrinsic] public static extern ushort Read(ref ushort location);
    [Intrinsic] public static extern int Read(ref int location);
    [Intrinsic] public static extern uint Read(ref uint location);
    [Intrinsic] public static extern long Read(ref long location);
    [Intrinsic] public static extern ulong Read(ref ulong location);
    [Intrinsic] public static extern nint Read(ref nint location);
    [Intrinsic] public static extern nuint Read(ref nuint location);

    [Intrinsic] public static extern void Write(ref bool location, bool value);
    [Intrinsic] public static extern void Write(ref byte location, byte value);
    [Intrinsic] public static extern void Write(ref sbyte location, sbyte value);
    [Intrinsic] public static extern void Write(ref short location, short value);
    [Intrinsic] public static extern void Write(ref ushort location, ushort value);
    [Intrinsic] public static extern void Write(ref int location, int value);
    [Intrinsic] public static extern void Write(ref uint location, uint value);
    [Intrinsic] public static extern void Write(ref long location, long value);
    [Intrinsic] public static extern void Write(ref ulong location, ulong value);
    [Intrinsic] public static extern void Write(ref nint location, nint value);
    [Intrinsic] public static extern void Write(ref nuint location, nuint value);
}
