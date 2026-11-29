namespace System;

// Roslyn lets the core library declare each primitive with a field of itself; the field is
// what gives the struct its size. Nothing reads it from C#, hence the warning pragma.
#pragma warning disable CS0169

public struct Boolean { private bool _value; }

public struct Char
{
    public const char MinValue = '\0';
    public const char MaxValue = '￿';
    private char _value;
}

public struct SByte
{
    public const sbyte MinValue = -128;
    public const sbyte MaxValue = 127;
    private sbyte _value;
}

public struct Byte
{
    public const byte MinValue = 0;
    public const byte MaxValue = 255;
    private byte _value;
}

public struct Int16
{
    public const short MinValue = -32768;
    public const short MaxValue = 32767;
    private short _value;
}

public struct UInt16
{
    public const ushort MinValue = 0;
    public const ushort MaxValue = 65535;
    private ushort _value;
}

public struct Int32
{
    public const int MinValue = -2147483648;
    public const int MaxValue = 2147483647;
    private int _value;
}

public struct UInt32
{
    public const uint MinValue = 0;
    public const uint MaxValue = 4294967295;
    private uint _value;
}

public struct Int64
{
    public const long MinValue = -9223372036854775808;
    public const long MaxValue = 9223372036854775807;
    private long _value;
}

public struct UInt64
{
    public const ulong MinValue = 0;
    public const ulong MaxValue = 18446744073709551615;
    private ulong _value;
}

public struct Single
{
    public const float MinValue = -3.40282347E+38f;
    public const float MaxValue = 3.40282347E+38f;
    public const float Epsilon = 1.401298E-45f;
    public const float NaN = 0.0f / 0.0f;
    public const float PositiveInfinity = 1.0f / 0.0f;
    public const float NegativeInfinity = -1.0f / 0.0f;
    private float _value;
}

public struct Double
{
    public const double MinValue = -1.7976931348623157E+308;
    public const double MaxValue = 1.7976931348623157E+308;
    public const double Epsilon = 4.9406564584124654E-324;
    public const double NaN = 0.0 / 0.0;
    public const double PositiveInfinity = 1.0 / 0.0;
    public const double NegativeInfinity = -1.0 / 0.0;
    private double _value;
}

public unsafe struct IntPtr { private void* _value; }
public unsafe struct UIntPtr { private void* _value; }
