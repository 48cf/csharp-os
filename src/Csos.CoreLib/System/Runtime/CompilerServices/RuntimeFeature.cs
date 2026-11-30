namespace System.Runtime.CompilerServices;

/// <summary>What the runtime supports. Roslyn checks for these fields before using the features.</summary>
public static class RuntimeFeature
{
    /// <summary>Interface methods with bodies.</summary>
    public const string DefaultImplementationsOfInterfaces = nameof(DefaultImplementationsOfInterfaces);

    /// <summary>delegate* unmanaged&lt;...&gt; without a calling convention: the platform's C one.</summary>
    public const string UnmanagedSignatureCallingConvention = nameof(UnmanagedSignatureCallingConvention);

    /// <summary>nint and nuint are System.IntPtr and System.UIntPtr, with the arithmetic and conversions built in.</summary>
    public const string NumericIntPtr = nameof(NumericIntPtr);

    /// <summary>ref fields, in ref structs (Span&lt;T&gt;'s reference).</summary>
    public const string ByRefFields = nameof(ByRefFields);
}
