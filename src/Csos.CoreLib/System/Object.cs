using System.Runtime.CompilerServices;

namespace System;

/// <summary>
/// The root of every reference type. Its one hidden field, the pointer to the object's type, is
/// laid out by csosc rather than declared here.
/// </summary>
public class Object
{
    public Object()
    {
    }

    /// <summary>Whether the object equals this one: by default, whether it's the same object.</summary>
    public virtual bool Equals(object obj) => this == obj;

    /// <summary>
    /// A hash code for the object, equal for objects that are Equal. By default, from the
    /// object's address, which never changes: the garbage collector doesn't move objects.
    /// </summary>
    public virtual int GetHashCode() => RuntimeHelpers.GetHashCode(this);

    /// <summary>A text form of the object: by default, its type's name.</summary>
    public virtual string ToString() => RuntimeHelpers.GetTypeName(this);

    public static bool ReferenceEquals(object objA, object objB) => objA == objB;

    /// <summary>Whether both are null, or objA.Equals(objB).</summary>
    public static bool Equals(object objA, object objB)
    {
        if (objA == objB)
            return true;
        if (objA == null || objB == null)
            return false;
        return objA.Equals(objB);
    }

    /// <summary>A new object of this one's type, with a copy of its fields (shallow: references are copied, not what they refer to).</summary>
    [Intrinsic]
    protected extern object MemberwiseClone();
}

/// <summary>The base of every value type, when boxed.</summary>
public abstract unsafe class ValueType
{
    /// <summary>
    /// Whether obj is a boxed value of the same type with the same bits. (.NET compares field by
    /// field, calling Equals on each; for a struct with padding or floating-point fields, or
    /// references to objects that are Equal without being the same, implement IEquatable&lt;T&gt;.)
    /// </summary>
    public override bool Equals(object obj)
    {
        if (obj == null || RuntimeHelpers.GetMethodTable(this) != RuntimeHelpers.GetMethodTable(obj))
            return false;
        int size = RuntimeHelpers.GetBoxedValueSize(this);
        object self = this;
        byte* a = (byte*)Unsafe.As<object, nint>(ref self) + sizeof(nint);
        byte* b = (byte*)Unsafe.As<object, nint>(ref obj) + sizeof(nint);
        for (int i = 0; i < size; i++)
        {
            if (a[i] != b[i])
                return false;
        }
        return true;
    }

    /// <summary>A hash of the value's bits.</summary>
    public override int GetHashCode()
    {
        int size = RuntimeHelpers.GetBoxedValueSize(this);
        object self = this;
        byte* p = (byte*)Unsafe.As<object, nint>(ref self) + sizeof(nint);
        uint hash = 2166136261;
        for (int i = 0; i < size; i++)
            hash = (hash ^ p[i]) * 16777619;
        return (int)hash;
    }
}

public abstract class Enum : ValueType
{
}

public struct Void
{
}
