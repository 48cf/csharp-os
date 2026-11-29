namespace System;

/// <summary>
/// The base of every array type. An array is laid out as this class declares it: the header,
/// the length, then the elements, inline, starting right after (csosc and the runtime agree).
/// </summary>
public abstract class Array
{
    // Only ever set by the runtime, when it allocates the array.
#pragma warning disable CS0649
    private readonly int _length;
#pragma warning restore CS0649

    public int Length => _length;
}
