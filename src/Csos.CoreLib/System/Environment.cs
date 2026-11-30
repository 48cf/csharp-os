using System.Runtime.CompilerServices;

namespace System;

public static class Environment
{
    /// <summary>
    /// Stops the program at once: no finally blocks, nothing else. csosc compiles it to a trap
    /// instruction (llvm.trap); the message isn't shown anywhere yet.
    /// </summary>
#pragma warning disable CS0626 // extern without DllImport: csosc implements it
    [Intrinsic]
    public static extern void FailFast(string message);
#pragma warning restore CS0626
}
