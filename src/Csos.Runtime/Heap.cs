namespace Csos.Runtime;

/// <summary>
/// The GC heap. For now a bump allocator that never frees: allocations come out of one region,
/// in order, until it runs out. The region is reserved address space, which the heap asks its
/// owner to back with memory (commit) as it grows.
/// </summary>
public static unsafe class Heap
{
    /// <summary>How much more the heap commits at a time, at least.</summary>
    private const nuint CommitGranularity = 1024 * 1024;

    private static byte* _start;
    private static byte* _next;
    private static byte* _committedEnd;
    private static byte* _end;
    private static delegate*<byte*, nuint, bool> _commit;

    /// <summary>How many bytes of address space the heap has.</summary>
    public static nuint Size => (nuint)(_end - _start);

    /// <summary>How many bytes are backed by memory.</summary>
    public static nuint Committed => (nuint)(_committedEnd - _start);

    /// <summary>How many bytes have been allocated (with each allocation rounded up to 16).</summary>
    public static nuint Used => (nuint)(_next - _start);

    /// <summary>
    /// Hands the heap the memory [start, start + size), which must be 16-byte aligned and
    /// already usable. Called once, before anything allocates.
    /// </summary>
    public static void Init(byte* start, nuint size) => Init(start, size, size, null);

    /// <summary>
    /// Hands the heap the address space [start, start + reserved), of which the first committed
    /// bytes are usable; start must be 16-byte aligned. commit(address, size) is called to make
    /// more of it usable, at page-aligned addresses and sizes, and returns false when it can't.
    /// Called once, before anything allocates.
    /// </summary>
    public static void Init(byte* start, nuint reserved, nuint committed, delegate*<byte*, nuint, bool> commit)
    {
        _start = start;
        _next = start;
        _committedEnd = start + committed;
        _end = start + reserved;
        _commit = commit;
        ThrowHelpers.PreallocateOutOfMemoryException();
    }

    /// <summary>Returns size bytes of zeroed, 16-byte aligned memory, or null when the heap is full.</summary>
    public static void* Alloc(nuint size)
    {
        size = (size + 15) & ~(nuint)15;
        if ((nuint)(_end - _next) < size)
            return null;
        if ((nuint)(_committedEnd - _next) < size && !Commit(size - (nuint)(_committedEnd - _next)))
            return null;

        byte* p = _next;
        _next += size;
        for (nuint i = 0; i < size; i++)
            p[i] = 0;
        return p;
    }

    /// <summary>Commits at least size more bytes past the committed end.</summary>
    private static bool Commit(nuint size)
    {
        if (_commit == null)
            return false;
        size = (size + CommitGranularity - 1) & ~(CommitGranularity - 1);
        if (size > (nuint)(_end - _committedEnd))
            size = (nuint)(_end - _committedEnd);
        if (!_commit(_committedEnd, size))
            return false;
        _committedEnd += size;
        return true;
    }
}
