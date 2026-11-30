using System.Runtime.CompilerServices;

namespace System.Collections.Generic;

/// <summary>Compares values of a type for equality, and hashes them.</summary>
public abstract class EqualityComparer<T> : IEqualityComparer<T>
{
    private static EqualityComparer<T> s_default;

    /// <summary>
    /// The comparer for T: IEquatable&lt;T&gt;'s Equals if T implements it (so values aren't
    /// boxed to compare), otherwise Object.Equals.
    /// </summary>
    public static EqualityComparer<T> Default => s_default ??= CreateDefault();

    /// <summary>csosc picks the comparer, knowing what T is.</summary>
    [Intrinsic]
    private static extern EqualityComparer<T> CreateDefault();

    public abstract bool Equals(T x, T y);
    public abstract int GetHashCode(T obj);
}

internal sealed class GenericEqualityComparer<T> : EqualityComparer<T> where T : IEquatable<T>
{
    public override bool Equals(T x, T y)
    {
        if (x != null)
            return y != null && x.Equals(y);
        return y == null;
    }

    public override int GetHashCode(T obj) => obj == null ? 0 : obj.GetHashCode();
}

internal sealed class ObjectEqualityComparer<T> : EqualityComparer<T>
{
    public override bool Equals(T x, T y)
    {
        if (x != null)
            return y != null && x.Equals(y);
        return y == null;
    }

    public override int GetHashCode(T obj) => obj == null ? 0 : obj.GetHashCode();
}

/// <summary>Orders values of a type.</summary>
public abstract class Comparer<T> : IComparer<T>
{
    private static Comparer<T> s_default;

    /// <summary>The comparer for T: IComparable&lt;T&gt;'s CompareTo if T implements it, otherwise IComparable's. Null comes first.</summary>
    public static Comparer<T> Default => s_default ??= CreateDefault();

    [Intrinsic]
    private static extern Comparer<T> CreateDefault();

    /// <summary>A comparer that calls the delegate.</summary>
    public static Comparer<T> Create(Comparison<T> comparison) =>
        comparison == null ? throw new ArgumentNullException(nameof(comparison)) : new ComparisonComparer<T>(comparison);

    public abstract int Compare(T x, T y);
}

internal sealed class GenericComparer<T> : Comparer<T> where T : IComparable<T>
{
    public override int Compare(T x, T y)
    {
        if (x != null)
            return y != null ? x.CompareTo(y) : 1;
        return y != null ? -1 : 0;
    }
}

internal sealed class ObjectComparer<T> : Comparer<T>
{
    public override int Compare(T x, T y)
    {
        if (x == null)
            return y == null ? 0 : -1;
        if (y == null)
            return 1;
        if (x is IComparable comparable)
            return comparable.CompareTo(y);
        throw new InvalidOperationException("Failed to compare two elements: neither implements IComparable.");
    }
}

internal sealed class ComparisonComparer<T>(Comparison<T> comparison) : Comparer<T>
{
    public override int Compare(T x, T y) => comparison(x, y);
}
