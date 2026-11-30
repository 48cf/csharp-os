using System.Collections.Generic;

namespace System;

/// <summary>
/// A value type's value, or none: C#'s T?. Boxing one without a value gives null, and with one,
/// the boxed value itself (csosc does that); unboxing goes the other way.
/// </summary>
public struct Nullable<T> where T : struct
{
    // csosc reads these by name, boxing and unboxing.
    private readonly bool hasValue;
    internal T value;

    public Nullable(T value)
    {
        this.value = value;
        hasValue = true;
    }

    public readonly bool HasValue => hasValue;

    public readonly T Value => hasValue ? value : throw new InvalidOperationException("Nullable object must have a value.");

    public readonly T GetValueOrDefault() => value;

    public readonly T GetValueOrDefault(T defaultValue) => hasValue ? value : defaultValue;

    public override bool Equals(object other)
    {
        if (!hasValue)
            return other == null;
        return other != null && value.Equals(other);
    }

    public override int GetHashCode() => hasValue ? value.GetHashCode() : 0;

    public override string ToString() => hasValue ? value.ToString() : "";

    public static implicit operator T?(T value) => new T?(value);

    public static explicit operator T(T? value) => value.Value;
}

public static class Nullable
{
    public static int Compare<T>(T? n1, T? n2) where T : struct
    {
        if (n1.HasValue)
            return n2.HasValue ? Comparer<T>.Default.Compare(n1.GetValueOrDefault(), n2.GetValueOrDefault()) : 1;
        return n2.HasValue ? -1 : 0;
    }

    public static bool Equals<T>(T? n1, T? n2) where T : struct
    {
        if (n1.HasValue)
            return n2.HasValue && EqualityComparer<T>.Default.Equals(n1.GetValueOrDefault(), n2.GetValueOrDefault());
        return !n2.HasValue;
    }
}
