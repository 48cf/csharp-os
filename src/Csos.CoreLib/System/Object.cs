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

    /// <summary>A new object of this one's type, with a copy of its fields (shallow: references are copied, not what they refer to).</summary>
    [Intrinsic]
    protected extern object MemberwiseClone();
}

public abstract class ValueType
{
}

public abstract class Enum : ValueType
{
}

public struct Void
{
}
