namespace System;

/// <summary>The base of all exceptions.</summary>
public class Exception
{
    // While the exception is thrown, the unwinder's bookkeeping: the Itanium C++ ABI's
    // _Unwind_Exception, which Csos.Runtime fills in and hands to _Unwind_RaiseException. csosc
    // and the runtime expect these four fields first, right after the object header, so a
    // pointer to them and a pointer to the exception are a fixed distance apart; and since they
    // live in the exception, throwing never allocates.
#pragma warning disable CS0169, CS0649 // only Csos.Runtime uses these, through pointers
    private ulong _exceptionClass;
    private nint _exceptionCleanup;
    private nuint _unwindPrivate1;
    private nuint _unwindPrivate2;
#pragma warning restore CS0169, CS0649

    private readonly string _message;
    private readonly Exception _innerException;

    public Exception()
    {
    }

    public Exception(string message)
    {
        _message = message;
    }

    public Exception(string message, Exception innerException)
    {
        _message = message;
        _innerException = innerException;
    }

    /// <summary>The message the exception was created with, or by default one naming its type.</summary>
    public virtual string Message => _message ?? "Exception of type '" + GetType() + "' was thrown.";

    /// <summary>The exception's type and message, and its inner exception's.</summary>
    public override string ToString()
    {
        string text = GetType() + ": " + Message;
        return _innerException == null ? text : text + " ---> " + _innerException.ToString();
    }

    /// <summary>The name of the exception's type (csos has no System.Type yet).</summary>
    private string GetType() => System.Runtime.CompilerServices.RuntimeHelpers.GetTypeName(this);

    /// <summary>The exception this one was thrown because of, if any.</summary>
    public Exception InnerException => _innerException;
}
