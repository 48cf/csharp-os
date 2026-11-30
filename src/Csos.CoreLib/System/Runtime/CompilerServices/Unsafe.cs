namespace System.Runtime.CompilerServices;

/// <summary>Operations C# doesn't allow, for low-level code. csosc implements them; none of them checks anything.</summary>
#pragma warning disable CS0626 // extern without DllImport: csosc implements these
public static unsafe class Unsafe
{
    /// <summary>The address of the variable: for a variable holding a reference, the address of that reference.</summary>
    [Intrinsic]
    public static extern void* AsPointer<T>(ref T value);
}
