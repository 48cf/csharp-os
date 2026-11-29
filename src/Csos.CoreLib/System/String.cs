namespace System;

// _firstChar is only ever addressed by csosc and the runtime.
#pragma warning disable CS0169, CS0649

/// <summary>
/// An immutable UTF-16 string. Its characters are stored inline after the length, starting at
/// _firstChar, so a string is one allocation sized by csosc and the runtime.
/// </summary>
public sealed class String
{
    private readonly int _length;
    private char _firstChar;

    public int Length => _length;

    /// <summary>The character at the index.</summary>
    /// <remarks>TODO: check the index against Length once there are exceptions to throw.</remarks>
    public unsafe char this[int index]
    {
        get
        {
            fixed (char* chars = &_firstChar)
                return chars[index];
        }
    }
}

/// <summary>The base of every array type. Arrays, like strings, store their elements inline.</summary>
public abstract class Array
{
}
