namespace System;

/// <summary>A type whose values can be compared for equality with each other, without boxing.</summary>
public interface IEquatable<T>
{
    bool Equals(T other);
}

/// <summary>A type whose values are ordered: CompareTo is negative, zero or positive as this one comes before, with, or after obj.</summary>
public interface IComparable
{
    int CompareTo(object obj);
}

/// <summary>A type whose values are ordered, compared without boxing.</summary>
public interface IComparable<in T>
{
    int CompareTo(T other);
}

/// <summary>Something that provides formatting information (a culture, in .NET). csos formats invariantly, and ignores it.</summary>
public interface IFormatProvider
{
    object GetFormat(Type formatType);
}

/// <summary>A value that can be formatted with a format string ("X8", "D3", ...).</summary>
public interface IFormattable
{
    string ToString(string format, IFormatProvider formatProvider);
}

/// <summary>A type's description. csos has no reflection yet: this only exists for IFormatProvider's signature.</summary>
public abstract class Type
{
}
