using System.Runtime.CompilerServices;

namespace System.Threading;

/// <summary>
/// Atomic operations on memory threads share: each happens all at once as far as any other
/// thread (or processor) can tell, and is a full memory barrier, as in .NET. csosc compiles each
/// to an LLVM atomic instruction (cmpxchg, atomicrmw, fence) with sequentially consistent
/// ordering.
/// </summary>
#pragma warning disable CS0626 // extern without DllImport: csosc implements these
public static class Interlocked
{
    /// <summary>Stores value in location1 if it holds comparand; returns what it held.</summary>
    [Intrinsic] public static extern int CompareExchange(ref int location1, int value, int comparand);
    [Intrinsic] public static extern uint CompareExchange(ref uint location1, uint value, uint comparand);
    [Intrinsic] public static extern long CompareExchange(ref long location1, long value, long comparand);
    [Intrinsic] public static extern ulong CompareExchange(ref ulong location1, ulong value, ulong comparand);
    [Intrinsic] public static extern nint CompareExchange(ref nint location1, nint value, nint comparand);
    [Intrinsic] public static extern nuint CompareExchange(ref nuint location1, nuint value, nuint comparand);
    [Intrinsic] public static extern object CompareExchange(ref object location1, object value, object comparand);
    [Intrinsic] public static extern T CompareExchange<T>(ref T location1, T value, T comparand) where T : class;

    /// <summary>Stores value in location1; returns what it held.</summary>
    [Intrinsic] public static extern int Exchange(ref int location1, int value);
    [Intrinsic] public static extern uint Exchange(ref uint location1, uint value);
    [Intrinsic] public static extern long Exchange(ref long location1, long value);
    [Intrinsic] public static extern ulong Exchange(ref ulong location1, ulong value);
    [Intrinsic] public static extern nint Exchange(ref nint location1, nint value);
    [Intrinsic] public static extern nuint Exchange(ref nuint location1, nuint value);
    [Intrinsic] public static extern object Exchange(ref object location1, object value);
    [Intrinsic] public static extern T Exchange<T>(ref T location1, T value) where T : class;

    /// <summary>Adds value to location1; returns the sum (what it holds now).</summary>
    [Intrinsic] public static extern int Add(ref int location1, int value);
    [Intrinsic] public static extern uint Add(ref uint location1, uint value);
    [Intrinsic] public static extern long Add(ref long location1, long value);
    [Intrinsic] public static extern ulong Add(ref ulong location1, ulong value);

    /// <summary>Ands value into location1; returns what it held.</summary>
    [Intrinsic] public static extern int And(ref int location1, int value);
    [Intrinsic] public static extern uint And(ref uint location1, uint value);
    [Intrinsic] public static extern long And(ref long location1, long value);
    [Intrinsic] public static extern ulong And(ref ulong location1, ulong value);

    /// <summary>Ors value into location1; returns what it held.</summary>
    [Intrinsic] public static extern int Or(ref int location1, int value);
    [Intrinsic] public static extern uint Or(ref uint location1, uint value);
    [Intrinsic] public static extern long Or(ref long location1, long value);
    [Intrinsic] public static extern ulong Or(ref ulong location1, ulong value);

    /// <summary>Orders every memory access before it before every one after it, for every thread.</summary>
    [Intrinsic] public static extern void MemoryBarrier();

    /// <summary>Adds 1 to location; returns the sum.</summary>
    public static int Increment(ref int location) => Add(ref location, 1);
    public static uint Increment(ref uint location) => Add(ref location, 1);
    public static long Increment(ref long location) => Add(ref location, 1);
    public static ulong Increment(ref ulong location) => Add(ref location, 1);

    /// <summary>Subtracts 1 from location; returns the difference.</summary>
    public static int Decrement(ref int location) => Add(ref location, -1);
    public static uint Decrement(ref uint location) => Add(ref location, uint.MaxValue);
    public static long Decrement(ref long location) => Add(ref location, -1);
    public static ulong Decrement(ref ulong location) => Add(ref location, ulong.MaxValue);

    /// <summary>Reads location all at once (which a 64-bit value is anyway, on csos's 64-bit processors).</summary>
    public static long Read(ref long location) => CompareExchange(ref location, 0, 0);
    public static ulong Read(ref ulong location) => CompareExchange(ref location, 0, 0);
}
