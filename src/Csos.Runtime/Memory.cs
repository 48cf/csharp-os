using System.Runtime.InteropServices;

namespace Csos.Runtime;

/// <summary>
/// The C library's memory functions. LLVM calls them itself (for struct copies and zeroing, for
/// one), so a freestanding program has to define them. csosc compiles every function without
/// recognizing loops as these functions, so they don't end up calling themselves.
/// </summary>
public static unsafe class Memory
{
    [UnmanagedCallersOnly(EntryPoint = "memcpy")]
    private static void* Copy(void* destination, void* source, nuint count)
    {
        byte* d = (byte*)destination;
        byte* s = (byte*)source;
        for (nuint i = 0; i < count; i++)
            d[i] = s[i];
        return destination;
    }

    [UnmanagedCallersOnly(EntryPoint = "memmove")]
    private static void* Move(void* destination, void* source, nuint count)
    {
        byte* d = (byte*)destination;
        byte* s = (byte*)source;
        if (d < s)
        {
            for (nuint i = 0; i < count; i++)
                d[i] = s[i];
        }
        else
        {
            // Copy backwards, in case the destination overlaps the end of the source.
            for (nuint i = count; i > 0; i--)
                d[i - 1] = s[i - 1];
        }
        return destination;
    }

    [UnmanagedCallersOnly(EntryPoint = "memset")]
    private static void* Set(void* destination, int value, nuint count)
    {
        byte* d = (byte*)destination;
        for (nuint i = 0; i < count; i++)
            d[i] = (byte)value;
        return destination;
    }

    [UnmanagedCallersOnly(EntryPoint = "memcmp")]
    private static int Compare(void* a, void* b, nuint count)
    {
        byte* x = (byte*)a;
        byte* y = (byte*)b;
        for (nuint i = 0; i < count; i++)
        {
            if (x[i] != y[i])
                return x[i] - y[i];
        }
        return 0;
    }
}
