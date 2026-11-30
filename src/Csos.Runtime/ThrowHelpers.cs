using System;

namespace Csos.Runtime;

/// <summary>
/// Throws the exceptions compiled code checks for: csosc calls these (by name) where an
/// instruction would divide by zero, use null, index past an array's end and so on.
/// </summary>
public static class ThrowHelpers
{
    // Allocated up front, by Heap.Init: there's no memory for it when it's needed.
    private static OutOfMemoryException s_outOfMemory;

    /// <summary>Allocates the OutOfMemoryException there won't be memory for later.</summary>
    internal static void PreallocateOutOfMemoryException() => s_outOfMemory = new OutOfMemoryException();

    public static void ThrowNullReferenceException() => throw new NullReferenceException();
    public static void ThrowDivideByZeroException() => throw new DivideByZeroException();
    public static void ThrowOverflowException() => throw new OverflowException();
    public static void ThrowIndexOutOfRangeException() => throw new IndexOutOfRangeException();
    public static void ThrowInvalidCastException() => throw new InvalidCastException();
    public static void ThrowArrayTypeMismatchException() => throw new ArrayTypeMismatchException();

    public static void ThrowOutOfMemoryException()
    {
        var exception = s_outOfMemory;
        if (exception == null)
            Environment.FailFast("out of memory, before there was even an OutOfMemoryException");
        throw exception;
    }
}
