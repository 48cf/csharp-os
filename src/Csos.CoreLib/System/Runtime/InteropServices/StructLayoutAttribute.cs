namespace System.Runtime.InteropServices;

public enum LayoutKind
{
    /// <summary>Fields in declaration order, each at its natural alignment (at most Pack).</summary>
    Sequential = 0,
    /// <summary>Each field at its [FieldOffset].</summary>
    Explicit = 2,
    /// <summary>The runtime chooses; csosc lays these out sequentially too.</summary>
    Auto = 3,
}

public enum CharSet
{
    None = 1,
    Ansi = 2,
    Unicode = 3,
    Auto = 4,
}

/// <summary>
/// How a struct's fields are laid out. Roslyn turns this into the type's layout flags and
/// ClassLayout row instead of keeping it as an attribute.
/// </summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct, Inherited = false)]
public sealed class StructLayoutAttribute : Attribute
{
    public StructLayoutAttribute(LayoutKind layoutKind)
    {
        Value = layoutKind;
    }

    public LayoutKind Value { get; }

    /// <summary>The most any field is aligned to; 0 for natural alignment.</summary>
    public int Pack;

    /// <summary>The struct's minimum size in bytes.</summary>
    public int Size;

    public CharSet CharSet;
}

/// <summary>A field's offset in bytes in an explicit layout struct.</summary>
[AttributeUsage(AttributeTargets.Field, Inherited = false)]
public sealed class FieldOffsetAttribute : Attribute
{
    public FieldOffsetAttribute(int offset)
    {
        Value = offset;
    }

    public int Value { get; }
}
