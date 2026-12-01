using System;
using System.Collections.Generic;

namespace Csos.Kernel.Memory;

/// <summary>A run of physical memory a device reads or writes.</summary>
internal readonly struct DmaSegment(ulong physical, ulong length)
{
    public ulong Physical { get; } = physical;
    public ulong Length { get; } = length;

    public override string ToString() => $"0x{Physical:x}+0x{Length:x}";
}

/// <summary>
/// The memory one I/O moves, as a device sees it: physical segments, in order, which drivers
/// hand to the device as they are (a descriptor, or a TRB, each). It's described once, where
/// the memory comes from, and every layer on the way down only slices it: nothing copies what
/// it describes.
/// </summary>
/// <remarks>
/// It holds what the memory belongs to (an <see cref="IoBuffer"/>, a <see cref="DmaBuffer"/>),
/// so the memory stays the device's to use as long as the list is: the garbage collector
/// doesn't move objects, and doesn't free what the list holds. Adjacent segments that are
/// adjacent in physical memory too are one.
/// </remarks>
internal sealed unsafe class ScatterGatherList
{
    private readonly DmaSegment[] _segments;
    // What the memory belongs to: kept alive with the list.
    private readonly object _owner;

    private ScatterGatherList(DmaSegment[] segments, ulong length, object owner)
    {
        _segments = segments;
        _owner = owner;
        Length = length;
    }

    /// <summary>How many bytes it describes.</summary>
    public ulong Length { get; }

    /// <summary>How many segments it has.</summary>
    public int Count => _segments.Length;

    public DmaSegment this[int index] => _segments[index];

    /// <summary>The whole of a DMA buffer's bytes from the offset: one segment.</summary>
    public static ScatterGatherList Of(DmaBuffer buffer, ulong offset, ulong length)
    {
        if (offset > buffer.Length || length > buffer.Length - offset)
            throw new ArgumentOutOfRangeException(nameof(offset), $"bytes 0x{offset:x}+0x{length:x} aren't in a 0x{buffer.Length:x}-byte DMA buffer");
        return new ScatterGatherList(length == 0 ? [] : [new DmaSegment(buffer.Physical + offset, length)], length, buffer);
    }

    /// <summary>
    /// Memory the kernel's page tables map at the address (the heap's, say), which mustn't be
    /// unmapped while the list's in use: what the owner keeps alive. Walks the page tables once.
    /// </summary>
    internal static ScatterGatherList OfKernelMemory(ulong address, ulong length, object owner)
    {
        var segments = new List<DmaSegment>();
        ulong end = address + length;
        for (ulong virt = address; virt < end;)
        {
            ulong pageEnd = (virt & ~(Paging.PageSize - 1)) + Paging.PageSize;
            ulong piece = (pageEnd < end ? pageEnd : end) - virt;
            ulong physical = Paging.Translate(KernelAddressSpace.Root, virt);
            if (physical == ulong.MaxValue)
                throw new InvalidOperationException($"0x{virt:x} isn't mapped, so a device can't reach it");
            Append(segments, physical, piece);
            virt += piece;
        }
        return new ScatterGatherList(segments.ToArray(), length, owner);
    }

    /// <summary>The bytes from the offset: the same memory, described from there on. Copies nothing it describes.</summary>
    public ScatterGatherList Slice(ulong offset, ulong length)
    {
        if (offset > Length || length > Length - offset)
            throw new ArgumentOutOfRangeException(nameof(offset), $"bytes 0x{offset:x}+0x{length:x} of a 0x{Length:x}-byte list");
        if (offset == 0 && length == Length)
            return this;
        var segments = new List<DmaSegment>();
        ulong position = 0, end = offset + length;
        foreach (var segment in _segments)
        {
            ulong segmentEnd = position + segment.Length;
            if (segmentEnd > offset && position < end)
            {
                ulong from = offset > position ? offset - position : 0;
                ulong to = (end < segmentEnd ? end : segmentEnd) - position;
                segments.Add(new DmaSegment(segment.Physical + from, to - from));
            }
            position = segmentEnd;
            if (position >= end)
                break;
        }
        return new ScatterGatherList(segments.ToArray(), length, _owner);
    }

    /// <summary>
    /// Its segments, cut to what a device takes: none longer than maxLength, and none crossing a
    /// multiple of the boundary (0: no boundary), as xHCI's TRBs mustn't cross 64 KiB.
    /// </summary>
    public DmaSegment[] Split(ulong maxLength, ulong boundary = 0)
    {
        if (maxLength == 0)
            throw new ArgumentOutOfRangeException(nameof(maxLength));
        var pieces = new List<DmaSegment>();
        foreach (var segment in _segments)
        {
            ulong physical = segment.Physical, left = segment.Length;
            while (left > 0)
            {
                ulong piece = left < maxLength ? left : maxLength;
                if (boundary != 0)
                {
                    ulong toBoundary = boundary - physical % boundary;
                    if (piece > toBoundary)
                        piece = toBoundary;
                }
                pieces.Add(new DmaSegment(physical, piece));
                physical += piece;
                left -= piece;
            }
        }
        return pieces.ToArray();
    }

    /// <summary>Whether every byte is below the address (as a device that only addresses 32 bits needs).</summary>
    public bool IsBelow(ulong limit)
    {
        foreach (var segment in _segments)
        {
            if (segment.Physical + segment.Length > limit)
                return false;
        }
        return true;
    }

    /// <summary>Copies what it describes into the span, from the offset on (through the direct map): for a driver that must bounce.</summary>
    public void CopyTo(ulong offset, Span<byte> destination)
    {
        int done = 0;
        foreach (var (pointer, length) in Pieces(offset, (ulong)destination.Length))
        {
            new ReadOnlySpan<byte>((void*)pointer, length).CopyTo(destination.Slice(done, length));
            done += length;
        }
    }

    /// <summary>Copies the span into what it describes, from the offset on (through the direct map): for a driver that must bounce.</summary>
    public void CopyFrom(ulong offset, ReadOnlySpan<byte> source)
    {
        int done = 0;
        foreach (var (pointer, length) in Pieces(offset, (ulong)source.Length))
        {
            source.Slice(done, length).CopyTo(new Span<byte>((void*)pointer, length));
            done += length;
        }
    }

    /// <summary>Where the bytes from the offset are, in the direct map, segment by segment.</summary>
    private List<(IntPtr Pointer, int Length)> Pieces(ulong offset, ulong length)
    {
        var slice = Slice(offset, length);
        var pieces = new List<(IntPtr, int)>(slice.Count);
        foreach (var segment in slice._segments)
            pieces.Add(((IntPtr)PhysicalMemory.ToVirtual(segment.Physical), (int)segment.Length));
        return pieces;
    }

    private static void Append(List<DmaSegment> segments, ulong physical, ulong length)
    {
        if (segments.Count > 0)
        {
            var last = segments[segments.Count - 1];
            if (last.Physical + last.Length == physical)
            {
                segments[segments.Count - 1] = new DmaSegment(last.Physical, last.Length + length);
                return;
            }
        }
        segments.Add(new DmaSegment(physical, length));
    }

    public override string ToString() => $"{Length} bytes in {Count} segments";
}
