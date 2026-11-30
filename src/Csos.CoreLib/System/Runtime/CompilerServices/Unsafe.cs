namespace System.Runtime.CompilerServices;

/// <summary>Operations C# doesn't allow, for low-level code. csosc implements them; none of them checks anything.</summary>
#pragma warning disable CS0626 // extern without DllImport: csosc implements these
public static unsafe class Unsafe
{
    /// <summary>The address of the variable: for a variable holding a reference, the address of that reference.</summary>
    [Intrinsic]
    public static extern void* AsPointer<T>(ref T value);

    /// <summary>The variable at the address.</summary>
    [Intrinsic]
    public static extern ref T AsRef<T>(void* source);

    /// <summary>The same variable, as one of another type.</summary>
    [Intrinsic]
    public static extern ref TTo As<TFrom, TTo>(ref TFrom source);

    /// <summary>The variable elementOffset elements of type T after this one.</summary>
    [Intrinsic]
    public static extern ref T Add<T>(ref T source, int elementOffset);

    /// <summary>The variable elementOffset elements of type T after this one.</summary>
    [Intrinsic]
    public static extern ref T Add<T>(ref T source, nint elementOffset);

    /// <summary>Whether the two are the same variable.</summary>
    [Intrinsic]
    public static extern bool AreSame<T>(ref T left, ref T right);

    /// <summary>A reference to nothing, to compare with IsNullRef.</summary>
    [Intrinsic]
    public static extern ref T NullRef<T>();

    [Intrinsic]
    public static extern bool IsNullRef<T>(ref T source);

    /// <summary>sizeof(T), for any T.</summary>
    [Intrinsic]
    public static extern int SizeOf<T>();
}
