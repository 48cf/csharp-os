namespace System;

/// <summary>The base of all exceptions.</summary>
/// <remarks>csosc doesn't unwind yet: throwing traps, so nothing is ever caught.</remarks>
public class Exception
{
    private readonly string _message;

    public Exception()
    {
    }

    public Exception(string message)
    {
        _message = message;
    }

    public virtual string Message => _message;
}
