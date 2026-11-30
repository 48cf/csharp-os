namespace System;

/// <summary>Mathematical functions. So far, the smaller and bigger of two numbers, and keeping a number within a range.</summary>
public static unsafe class Math
{
    public static sbyte Min(sbyte val1, sbyte val2) => val1 <= val2 ? val1 : val2;
    public static byte Min(byte val1, byte val2) => val1 <= val2 ? val1 : val2;
    public static short Min(short val1, short val2) => val1 <= val2 ? val1 : val2;
    public static ushort Min(ushort val1, ushort val2) => val1 <= val2 ? val1 : val2;
    public static int Min(int val1, int val2) => val1 <= val2 ? val1 : val2;
    public static uint Min(uint val1, uint val2) => val1 <= val2 ? val1 : val2;
    public static long Min(long val1, long val2) => val1 <= val2 ? val1 : val2;
    public static ulong Min(ulong val1, ulong val2) => val1 <= val2 ? val1 : val2;
    public static nint Min(nint val1, nint val2) => val1 <= val2 ? val1 : val2;
    public static nuint Min(nuint val1, nuint val2) => val1 <= val2 ? val1 : val2;

    /// <summary>The smaller: NaN if either is, and -0 rather than +0, as in .NET.</summary>
    public static float Min(float val1, float val2) =>
        val1 != val2 ? (float.IsNaN(val1) ? val1 : val1 < val2 ? val1 : val2) : (IsNegative(val1) ? val1 : val2);

    /// <summary>The smaller: NaN if either is, and -0 rather than +0, as in .NET.</summary>
    public static double Min(double val1, double val2) =>
        val1 != val2 ? (double.IsNaN(val1) ? val1 : val1 < val2 ? val1 : val2) : (IsNegative(val1) ? val1 : val2);

    public static sbyte Max(sbyte val1, sbyte val2) => val1 >= val2 ? val1 : val2;
    public static byte Max(byte val1, byte val2) => val1 >= val2 ? val1 : val2;
    public static short Max(short val1, short val2) => val1 >= val2 ? val1 : val2;
    public static ushort Max(ushort val1, ushort val2) => val1 >= val2 ? val1 : val2;
    public static int Max(int val1, int val2) => val1 >= val2 ? val1 : val2;
    public static uint Max(uint val1, uint val2) => val1 >= val2 ? val1 : val2;
    public static long Max(long val1, long val2) => val1 >= val2 ? val1 : val2;
    public static ulong Max(ulong val1, ulong val2) => val1 >= val2 ? val1 : val2;
    public static nint Max(nint val1, nint val2) => val1 >= val2 ? val1 : val2;
    public static nuint Max(nuint val1, nuint val2) => val1 >= val2 ? val1 : val2;

    /// <summary>The bigger: NaN if either is, and +0 rather than -0, as in .NET.</summary>
    public static float Max(float val1, float val2) =>
        val1 != val2 ? (float.IsNaN(val1) ? val1 : val2 < val1 ? val1 : val2) : (IsNegative(val2) ? val1 : val2);

    /// <summary>The bigger: NaN if either is, and +0 rather than -0, as in .NET.</summary>
    public static double Max(double val1, double val2) =>
        val1 != val2 ? (double.IsNaN(val1) ? val1 : val2 < val1 ? val1 : val2) : (IsNegative(val2) ? val1 : val2);

    /// <summary>The value, unless it's below min (then min) or above max (then max). Throws if min is above max.</summary>
    public static sbyte Clamp(sbyte value, sbyte min, sbyte max) => (sbyte)Clamp((int)value, min, max);
    public static byte Clamp(byte value, byte min, byte max) => (byte)Clamp((uint)value, min, max);
    public static short Clamp(short value, short min, short max) => (short)Clamp((int)value, min, max);
    public static ushort Clamp(ushort value, ushort min, ushort max) => (ushort)Clamp((uint)value, min, max);

    public static int Clamp(int value, int min, int max)
    {
        if (min > max)
            ThrowMinMaxException();
        return value < min ? min : value > max ? max : value;
    }

    public static uint Clamp(uint value, uint min, uint max)
    {
        if (min > max)
            ThrowMinMaxException();
        return value < min ? min : value > max ? max : value;
    }

    public static long Clamp(long value, long min, long max)
    {
        if (min > max)
            ThrowMinMaxException();
        return value < min ? min : value > max ? max : value;
    }

    public static ulong Clamp(ulong value, ulong min, ulong max)
    {
        if (min > max)
            ThrowMinMaxException();
        return value < min ? min : value > max ? max : value;
    }

    public static nint Clamp(nint value, nint min, nint max) => (nint)Clamp((long)value, min, max);
    public static nuint Clamp(nuint value, nuint min, nuint max) => (nuint)Clamp((ulong)value, min, max);

    /// <summary>The value, unless it's below min (then min) or above max (then max); NaN stays NaN. Throws if min is above max.</summary>
    public static float Clamp(float value, float min, float max)
    {
        if (min > max)
            ThrowMinMaxException();
        return value < min ? min : value > max ? max : value;
    }

    public static double Clamp(double value, double min, double max)
    {
        if (min > max)
            ThrowMinMaxException();
        return value < min ? min : value > max ? max : value;
    }

    private static bool IsNegative(float value) => *(int*)&value < 0;

    private static bool IsNegative(double value) => *(long*)&value < 0;

    /// <summary>
    /// A constant message, not .NET's with the values in it: formatting them would pull string
    /// formatting into everything that clamps, the runtime's heap among it.
    /// </summary>
    private static void ThrowMinMaxException() => throw new ArgumentException("min cannot be greater than max.");
}
