namespace System;

// Roslyn lets the core library declare each primitive with a field of itself; the field is
// what gives the struct its size.
#pragma warning disable CS0169, CS1718 // CS1718: f != f, the test for NaN

public struct Boolean : IEquatable<bool>, IComparable<bool>, IComparable
{
    public static readonly string TrueString = "True";
    public static readonly string FalseString = "False";
    private bool _value;

    public bool Equals(bool other) => this == other;
    public override bool Equals(object obj) => obj is bool other && this == other;
    public override int GetHashCode() => this ? 1 : 0;
    public override string ToString() => this ? "True" : "False";
    public int CompareTo(bool other) => this == other ? 0 : this ? 1 : -1;
    public int CompareTo(object obj) => obj == null ? 1 : obj is bool other ? CompareTo(other) : throw new ArgumentException("Object must be of type Boolean.");
}

public struct Char : IEquatable<char>, IComparable<char>, IComparable
{
    public const char MinValue = '\0';
    public const char MaxValue = '\uffff';
    private char _value;

    public bool Equals(char other) => this == other;
    public override bool Equals(object obj) => obj is char other && this == other;
    public override int GetHashCode() => this | (this << 16);
    public override string ToString() => new string(this, 1);
    public int CompareTo(char other) => this - other;
    public int CompareTo(object obj) => obj == null ? 1 : obj is char other ? CompareTo(other) : throw new ArgumentException("Object must be of type Char.");

    // ASCII only, so far.
    public static bool IsDigit(char c) => c >= '0' && c <= '9';
    public static bool IsLetter(char c) => (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z');
    public static bool IsLetterOrDigit(char c) => IsLetter(c) || IsDigit(c);
    public static bool IsUpper(char c) => c >= 'A' && c <= 'Z';
    public static bool IsLower(char c) => c >= 'a' && c <= 'z';
    public static bool IsWhiteSpace(char c) => c == ' ' || (c >= '\t' && c <= '\r') || c == '\u00a0' || c == '\u0085';
    public static char ToUpper(char c) => IsLower(c) ? (char)(c - 32) : c;
    public static char ToLower(char c) => IsUpper(c) ? (char)(c + 32) : c;
    public static char ToUpperInvariant(char c) => ToUpper(c);
    public static char ToLowerInvariant(char c) => ToLower(c);
}

public struct SByte : IEquatable<sbyte>, IComparable<sbyte>, IComparable, IFormattable
{
    public const sbyte MinValue = -128;
    public const sbyte MaxValue = 127;
    private sbyte _value;

    public bool Equals(sbyte other) => this == other;
    public override bool Equals(object obj) => obj is sbyte other && this == other;
    public override int GetHashCode() => this;
    public int CompareTo(sbyte other) => this - other;
    public int CompareTo(object obj) => obj == null ? 1 : obj is sbyte other ? CompareTo(other) : throw new ArgumentException("Object must be of type SByte.");
    public override string ToString() => ToString(null);
    public string ToString(string format) => Number.FormatSigned(this, 1, format);
    public string ToString(string format, IFormatProvider provider) => ToString(format);
}

public struct Byte : IEquatable<byte>, IComparable<byte>, IComparable, IFormattable
{
    public const byte MinValue = 0;
    public const byte MaxValue = 255;
    private byte _value;

    public bool Equals(byte other) => this == other;
    public override bool Equals(object obj) => obj is byte other && this == other;
    public override int GetHashCode() => this;
    public int CompareTo(byte other) => this - other;
    public int CompareTo(object obj) => obj == null ? 1 : obj is byte other ? CompareTo(other) : throw new ArgumentException("Object must be of type Byte.");
    public override string ToString() => ToString(null);
    public string ToString(string format) => Number.FormatUnsigned(this, 1, format);
    public string ToString(string format, IFormatProvider provider) => ToString(format);
}

public struct Int16 : IEquatable<short>, IComparable<short>, IComparable, IFormattable
{
    public const short MinValue = -32768;
    public const short MaxValue = 32767;
    private short _value;

    public bool Equals(short other) => this == other;
    public override bool Equals(object obj) => obj is short other && this == other;
    public override int GetHashCode() => this;
    public int CompareTo(short other) => this - other;
    public int CompareTo(object obj) => obj == null ? 1 : obj is short other ? CompareTo(other) : throw new ArgumentException("Object must be of type Int16.");
    public override string ToString() => ToString(null);
    public string ToString(string format) => Number.FormatSigned(this, 2, format);
    public string ToString(string format, IFormatProvider provider) => ToString(format);
}

public struct UInt16 : IEquatable<ushort>, IComparable<ushort>, IComparable, IFormattable
{
    public const ushort MinValue = 0;
    public const ushort MaxValue = 65535;
    private ushort _value;

    public bool Equals(ushort other) => this == other;
    public override bool Equals(object obj) => obj is ushort other && this == other;
    public override int GetHashCode() => this;
    public int CompareTo(ushort other) => this - other;
    public int CompareTo(object obj) => obj == null ? 1 : obj is ushort other ? CompareTo(other) : throw new ArgumentException("Object must be of type UInt16.");
    public override string ToString() => ToString(null);
    public string ToString(string format) => Number.FormatUnsigned(this, 2, format);
    public string ToString(string format, IFormatProvider provider) => ToString(format);
}

public struct Int32 : IEquatable<int>, IComparable<int>, IComparable, IFormattable
{
    public const int MinValue = -2147483648;
    public const int MaxValue = 2147483647;
    private int _value;

    public bool Equals(int other) => this == other;
    public override bool Equals(object obj) => obj is int other && this == other;
    public override int GetHashCode() => (int)this;
    public int CompareTo(int other) => this < other ? -1 : this > other ? 1 : 0;
    public int CompareTo(object obj) => obj == null ? 1 : obj is int other ? CompareTo(other) : throw new ArgumentException("Object must be of type Int32.");
    public override string ToString() => ToString(null);
    public string ToString(string format) => Number.FormatSigned(this, 4, format);
    public string ToString(string format, IFormatProvider provider) => ToString(format);
}

public struct UInt32 : IEquatable<uint>, IComparable<uint>, IComparable, IFormattable
{
    public const uint MinValue = 0;
    public const uint MaxValue = 4294967295;
    private uint _value;

    public bool Equals(uint other) => this == other;
    public override bool Equals(object obj) => obj is uint other && this == other;
    public override int GetHashCode() => (int)this;
    public int CompareTo(uint other) => this < other ? -1 : this > other ? 1 : 0;
    public int CompareTo(object obj) => obj == null ? 1 : obj is uint other ? CompareTo(other) : throw new ArgumentException("Object must be of type UInt32.");
    public override string ToString() => ToString(null);
    public string ToString(string format) => Number.FormatUnsigned(this, 4, format);
    public string ToString(string format, IFormatProvider provider) => ToString(format);
}

public struct Int64 : IEquatable<long>, IComparable<long>, IComparable, IFormattable
{
    public const long MinValue = -9223372036854775808;
    public const long MaxValue = 9223372036854775807;
    private long _value;

    public bool Equals(long other) => this == other;
    public override bool Equals(object obj) => obj is long other && this == other;
    public override int GetHashCode() => (int)this ^ (int)(this >> 32);
    public int CompareTo(long other) => this < other ? -1 : this > other ? 1 : 0;
    public int CompareTo(object obj) => obj == null ? 1 : obj is long other ? CompareTo(other) : throw new ArgumentException("Object must be of type Int64.");
    public override string ToString() => ToString(null);
    public string ToString(string format) => Number.FormatSigned(this, 8, format);
    public string ToString(string format, IFormatProvider provider) => ToString(format);
}

public struct UInt64 : IEquatable<ulong>, IComparable<ulong>, IComparable, IFormattable
{
    public const ulong MinValue = 0;
    public const ulong MaxValue = 18446744073709551615;
    private ulong _value;

    public bool Equals(ulong other) => this == other;
    public override bool Equals(object obj) => obj is ulong other && this == other;
    public override int GetHashCode() => (int)this ^ (int)(this >> 32);
    public int CompareTo(ulong other) => this < other ? -1 : this > other ? 1 : 0;
    public int CompareTo(object obj) => obj == null ? 1 : obj is ulong other ? CompareTo(other) : throw new ArgumentException("Object must be of type UInt64.");
    public override string ToString() => ToString(null);
    public string ToString(string format) => Number.FormatUnsigned(this, 8, format);
    public string ToString(string format, IFormatProvider provider) => ToString(format);
}

public unsafe struct Single : IEquatable<float>, IComparable<float>, IComparable, IFormattable
{
    public const float MinValue = -3.40282347E+38f;
    public const float MaxValue = 3.40282347E+38f;
    public const float Epsilon = 1.401298E-45f;
    public const float NaN = 0.0f / 0.0f;
    public const float PositiveInfinity = 1.0f / 0.0f;
    public const float NegativeInfinity = -1.0f / 0.0f;
    private float _value;

    public static bool IsNaN(float f) => f != f;
    public static bool IsInfinity(float f) => f == PositiveInfinity || f == NegativeInfinity;
    public static bool IsFinite(float f) => !IsNaN(f) && !IsInfinity(f);

    /// <summary>As .NET has it, NaN equals NaN here (unlike with ==).</summary>
    public bool Equals(float other) => this == other || (IsNaN(this) && IsNaN(other));
    public override bool Equals(object obj) => obj is float other && Equals(other);
    public override int GetHashCode()
    {
        float value = this == 0 ? 0 : this; // -0.0 equals 0.0
        uint bits = *(uint*)&value; return (int)bits;
    }
    /// <summary>NaN comes first, as in .NET.</summary>
    public int CompareTo(float other) => this < other ? -1 : this > other ? 1 : this == other ? 0 : IsNaN(this) ? (IsNaN(other) ? 0 : -1) : 1;
    public int CompareTo(object obj) => obj == null ? 1 : obj is float other ? CompareTo(other) : throw new ArgumentException("Object must be of type Single.");
    public override string ToString() => Number.FormatFloat(this, 7);
    /// <summary>The format is ignored, so far.</summary>
    public string ToString(string format, IFormatProvider provider) => ToString();
}

public unsafe struct Double : IEquatable<double>, IComparable<double>, IComparable, IFormattable
{
    public const double MinValue = -1.7976931348623157E+308;
    public const double MaxValue = 1.7976931348623157E+308;
    public const double Epsilon = 4.9406564584124654E-324;
    public const double NaN = 0.0 / 0.0;
    public const double PositiveInfinity = 1.0 / 0.0;
    public const double NegativeInfinity = -1.0 / 0.0;
    private double _value;

    public static bool IsNaN(double f) => f != f;
    public static bool IsInfinity(double f) => f == PositiveInfinity || f == NegativeInfinity;
    public static bool IsFinite(double f) => !IsNaN(f) && !IsInfinity(f);

    /// <summary>As .NET has it, NaN equals NaN here (unlike with ==).</summary>
    public bool Equals(double other) => this == other || (IsNaN(this) && IsNaN(other));
    public override bool Equals(object obj) => obj is double other && Equals(other);
    public override int GetHashCode()
    {
        double value = this == 0 ? 0 : this; // -0.0 equals 0.0
        ulong bits = *(ulong*)&value; return (int)bits ^ (int)(bits >> 32);
    }
    /// <summary>NaN comes first, as in .NET.</summary>
    public int CompareTo(double other) => this < other ? -1 : this > other ? 1 : this == other ? 0 : IsNaN(this) ? (IsNaN(other) ? 0 : -1) : 1;
    public int CompareTo(object obj) => obj == null ? 1 : obj is double other ? CompareTo(other) : throw new ArgumentException("Object must be of type Double.");
    public override string ToString() => Number.FormatFloat(this, 15);
    /// <summary>The format is ignored, so far.</summary>
    public string ToString(string format, IFormatProvider provider) => ToString();
}

public unsafe struct IntPtr : IEquatable<nint>
{
    private void* _value;

    public static int Size => sizeof(nint);
    public bool Equals(nint other) => this == other;
    public override bool Equals(object obj) => obj is nint other && this == other;
    public override int GetHashCode() => (int)this ^ (int)((long)this >> 32);
    public override string ToString() => Number.FormatSigned(this, sizeof(nint), null);
    public string ToString(string format) => Number.FormatSigned(this, sizeof(nint), format);
}

public unsafe struct UIntPtr : IEquatable<nuint>
{
    private void* _value;

    public static int Size => sizeof(nuint);
    public bool Equals(nuint other) => this == other;
    public override bool Equals(object obj) => obj is nuint other && this == other;
    public override int GetHashCode() => (int)this ^ (int)((ulong)this >> 32);
    public override string ToString() => Number.FormatUnsigned(this, sizeof(nuint), null);
    public string ToString(string format) => Number.FormatUnsigned(this, sizeof(nuint), format);
}
