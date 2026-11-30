namespace System.Runtime.CompilerServices;

/// <summary>What the runtime supports. Roslyn checks for these fields before using the features.</summary>
public static class RuntimeFeature
{
    /// <summary>Interface methods with bodies.</summary>
    public const string DefaultImplementationsOfInterfaces = nameof(DefaultImplementationsOfInterfaces);

    /// <summary>delegate* unmanaged&lt;...&gt; without a calling convention: the platform's C one.</summary>
    public const string UnmanagedSignatureCallingConvention = nameof(UnmanagedSignatureCallingConvention);
}
