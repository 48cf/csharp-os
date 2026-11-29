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
