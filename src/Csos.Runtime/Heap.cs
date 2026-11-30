namespace Csos.Runtime;

/// <summary>
/// The GC heap. For now a bump allocator that never frees: allocations come out of one region,
/// in order, until it runs out.
/// </summary>
public static unsafe class Heap
{
    private static byte* _start;
    private static byte* _next;
    private static byte* _end;

    /// <summary>The heap's size in bytes.</summary>
    public static nuint Size => (nuint)(_end - _start);

    /// <summary>How many bytes have been allocated (with each allocation rounded up to 16).</summary>
    public static nuint Used => (nuint)(_next - _start);

    /// <summary>
    /// Hands the heap the region [start, start + size), which must be 16-byte aligned. The kernel
    /// calls this once during boot, before anything allocates.
    /// </summary>
    public static void Init(byte* start, nuint size)
    {
        _start = start;
        _next = start;
        _end = start + size;
        ThrowHelpers.PreallocateOutOfMemoryException();
    }

    /// <summary>Returns size bytes of zeroed, 16-byte aligned memory, or null when the heap is full.</summary>
    public static void* Alloc(nuint size)
    {
        size = (size + 15) & ~(nuint)15;
        if ((nuint)(_end - _next) < size)
            return null;

        byte* p = _next;
        _next += size;
        for (nuint i = 0; i < size; i++)
            p[i] = 0;
        return p;
    }
}
