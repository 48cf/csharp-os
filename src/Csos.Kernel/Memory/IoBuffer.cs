using System;

namespace Csos.Kernel.Memory;

/// <summary>
/// Memory to do I/O to and from: what's read from a disk lands in it, and what's written goes
/// from it, with nothing in between copying it. It's on the heap (which the garbage collector
/// never moves, and which stays mapped), so it's physically scattered as the heap's frames
/// happen to be; <see cref="ScatterGather"/> describes it as a device sees it.
/// </summary>
/// <remarks>
/// It starts on a page, if it's a page or more (so its segments are whole pages, but for the
/// last), or else on a multiple of its size rounded up to a power of 2 (so it doesn't cross a
/// page it needn't). While a device has it, nothing else may touch it.
/// </remarks>
internal sealed unsafe class IoBuffer
{
    private readonly byte[] _array;
    // Where in the array it starts: the first byte on its alignment.
    private readonly int _offset;

    /// <summary>Zeroed memory of the length, from the heap. Throws OutOfMemoryException if there's none.</summary>
    public IoBuffer(int length)
    {
        if (length <= 0)
            throw new ArgumentOutOfRangeException(nameof(length));
        int alignment = (int)Paging.PageSize;
        if (length < alignment)
        {
            alignment = 64;
            while (alignment < length)
                alignment *= 2;
        }
        _array = new byte[length + alignment - 1];
        ulong address;
        fixed (byte* pointer = _array)
            address = (ulong)pointer;
        ulong start = PhysicalMemory.AlignUp(address, (ulong)alignment);
        _offset = (int)(start - address);
        Length = length;
        ScatterGather = ScatterGatherList.OfKernelMemory(start, (ulong)length, this);
    }

    public int Length { get; }

    /// <summary>Its bytes, for the kernel to read and write.</summary>
    public Span<byte> Span => new Span<byte>(_array, _offset, Length);

    /// <summary>All of it, as a device sees it.</summary>
    public ScatterGatherList ScatterGather { get; }

    /// <summary>Some of it, as a device sees it.</summary>
    public ScatterGatherList Slice(int offset, int length) => ScatterGather.Slice((ulong)offset, (ulong)length);
}
