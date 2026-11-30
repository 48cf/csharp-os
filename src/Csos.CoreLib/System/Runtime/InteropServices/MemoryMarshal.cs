using System.Runtime.CompilerServices;

namespace System.Runtime.InteropServices;

#pragma warning disable CS0626 // extern without DllImport: csosc implements these
public static class MemoryMarshal
{
    /// <summary>A reference to the array's first element, or to where it would be in an empty array. Doesn't check for null.</summary>
    [Intrinsic]
    public static extern ref T GetArrayDataReference<T>(T[] array);
}
