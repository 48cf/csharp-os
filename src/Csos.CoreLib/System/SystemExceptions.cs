namespace System;

// The exceptions the runtime throws (where csosc's generated code checks for null, division by
// zero, ...) and the common ones library code throws, with .NET's default messages.

/// <summary>The base of the exceptions the runtime throws.</summary>
public class SystemException : Exception
{
    public SystemException() : base("System error.") { }
    public SystemException(string message) : base(message) { }
    public SystemException(string message, Exception innerException) : base(message, innerException) { }
}

public class ArithmeticException : SystemException
{
    public ArithmeticException() : base("Overflow or underflow in the arithmetic operation.") { }
    public ArithmeticException(string message) : base(message) { }
    public ArithmeticException(string message, Exception innerException) : base(message, innerException) { }
}

/// <summary>Integer division (or remainder) by zero.</summary>
public class DivideByZeroException : ArithmeticException
{
    public DivideByZeroException() : base("Attempted to divide by zero.") { }
    public DivideByZeroException(string message) : base(message) { }
    public DivideByZeroException(string message, Exception innerException) : base(message, innerException) { }
}

/// <summary>A result that doesn't fit: int.MinValue / -1, an array of negative length, ...</summary>
public class OverflowException : ArithmeticException
{
    public OverflowException() : base("Arithmetic operation resulted in an overflow.") { }
    public OverflowException(string message) : base(message) { }
    public OverflowException(string message, Exception innerException) : base(message, innerException) { }
}

/// <summary>An array index below zero or past the end.</summary>
public sealed class IndexOutOfRangeException : SystemException
{
    public IndexOutOfRangeException() : base("Index was outside the bounds of the array.") { }
    public IndexOutOfRangeException(string message) : base(message) { }
    public IndexOutOfRangeException(string message, Exception innerException) : base(message, innerException) { }
}

/// <summary>A field, method or array used through null.</summary>
public class NullReferenceException : SystemException
{
    public NullReferenceException() : base("Object reference not set to an instance of an object.") { }
    public NullReferenceException(string message) : base(message) { }
    public NullReferenceException(string message, Exception innerException) : base(message, innerException) { }
}

/// <summary>A cast (or unboxing) to a type the object isn't.</summary>
public class InvalidCastException : SystemException
{
    public InvalidCastException() : base("Specified cast is not valid.") { }
    public InvalidCastException(string message) : base(message) { }
    public InvalidCastException(string message, Exception innerException) : base(message, innerException) { }
}

/// <summary>Storing an object in an array that can't hold it: a string[] used as an object[] given a non-string.</summary>
public class ArrayTypeMismatchException : SystemException
{
    public ArrayTypeMismatchException() : base("Attempted to access an element as a type incompatible with the array.") { }
    public ArrayTypeMismatchException(string message) : base(message) { }
    public ArrayTypeMismatchException(string message, Exception innerException) : base(message, innerException) { }
}

/// <summary>The heap is full.</summary>
public class OutOfMemoryException : SystemException
{
    public OutOfMemoryException() : base("Insufficient memory to continue the execution of the program.") { }
    public OutOfMemoryException(string message) : base(message) { }
    public OutOfMemoryException(string message, Exception innerException) : base(message, innerException) { }
}

public class InvalidOperationException : SystemException
{
    public InvalidOperationException() : base("Operation is not valid due to the current state of the object.") { }
    public InvalidOperationException(string message) : base(message) { }
    public InvalidOperationException(string message, Exception innerException) : base(message, innerException) { }
}

/// <summary>Work that was canceled.</summary>
public class OperationCanceledException : SystemException
{
    public OperationCanceledException() : base("The operation was canceled.") { }
    public OperationCanceledException(string message) : base(message) { }
    public OperationCanceledException(string message, Exception innerException) : base(message, innerException) { }
    public OperationCanceledException(System.Threading.CancellationToken token) : this() { CancellationToken = token; }
    public OperationCanceledException(string message, System.Threading.CancellationToken token) : base(message) { CancellationToken = token; }

    /// <summary>The token whose cancellation this is, if any.</summary>
    public System.Threading.CancellationToken CancellationToken { get; }
}

/// <summary>Something that didn't happen in the time it was given.</summary>
public class TimeoutException : SystemException
{
    public TimeoutException() : base("The operation has timed out.") { }
    public TimeoutException(string message) : base(message) { }
    public TimeoutException(string message, Exception innerException) : base(message, innerException) { }
}

public class NotSupportedException : SystemException
{
    public NotSupportedException() : base("Specified method is not supported.") { }
    public NotSupportedException(string message) : base(message) { }
    public NotSupportedException(string message, Exception innerException) : base(message, innerException) { }
}

public class NotImplementedException : SystemException
{
    public NotImplementedException() : base("The method or operation is not implemented.") { }
    public NotImplementedException(string message) : base(message) { }
    public NotImplementedException(string message, Exception innerException) : base(message, innerException) { }
}

/// <summary>An argument that isn't valid.</summary>
public class ArgumentException : SystemException
{
    private readonly string _paramName;

    public ArgumentException() : base("Value does not fall within the expected range.") { }
    public ArgumentException(string message) : base(message) { }
    public ArgumentException(string message, Exception innerException) : base(message, innerException) { }
    public ArgumentException(string message, string paramName) : base(message) { _paramName = paramName; }

    public virtual string ParamName => _paramName;

    /// <summary>The message, and the parameter's name if there is one.</summary>
    public override string Message => _paramName == null ? base.Message : base.Message + " (Parameter '" + _paramName + "')";
}

public class ArgumentNullException : ArgumentException
{
    public ArgumentNullException() : base("Value cannot be null.") { }
    public ArgumentNullException(string paramName) : base("Value cannot be null.", paramName) { }
    public ArgumentNullException(string paramName, string message) : base(message, paramName) { }
}

public class ArgumentOutOfRangeException : ArgumentException
{
    public ArgumentOutOfRangeException() : base("Specified argument was out of the range of valid values.") { }
    public ArgumentOutOfRangeException(string paramName) : base("Specified argument was out of the range of valid values.", paramName) { }
    public ArgumentOutOfRangeException(string paramName, string message) : base(message, paramName) { }
}

/// <summary>A string that isn't in the expected format: a format string, or a number to parse.</summary>
public class FormatException : SystemException
{
    public FormatException() : base("One of the identified items was in an invalid format.") { }
    public FormatException(string message) : base(message) { }
    public FormatException(string message, Exception innerException) : base(message, innerException) { }
}
