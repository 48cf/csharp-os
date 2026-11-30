using System;
using System.Runtime.InteropServices;

namespace Csos.Runtime;

/// <summary>
/// The garbage-collected heap: where every object lives. Objects never move.
/// </summary>
/// <remarks>
/// <para>
/// The heap is a range of reserved address space, which it asks its owner to back with memory
/// (commit) as it grows. It starts with its metadata, then is cut into 16 KiB spans. A span
/// either holds small objects of one size class (cells of 16 bytes up to 4 KiB, with four
/// classes between each power of two and the next), or is part of a large object, which gets
/// as many whole spans as it needs.
/// </para>
/// <para>
/// The span table, one entry per span, says what each span is, so the collector can tell
/// whether any address points into an object (and which). A small object span starts with a
/// header: its cell size, its free cells as a list, and two bitmaps, the cells allocated and the
/// cells the collector marked. A large object's first span starts with its size and mark.
/// </para>
/// </remarks>
public static unsafe class Heap
{
    public const nuint SpanSize = 16 * 1024;
    /// <summary>The largest small object; anything bigger gets spans of its own.</summary>
    private const nuint MaxSmallSize = 4096;
    private const int SizeClassCount = 28;
    /// <summary>How many spans the heap commits at a time, at least.</summary>
    private const nuint CommitSpans = 16;
    /// <summary>How many objects the collector's mark stack holds before it overflows (and the collector rescans the heap).</summary>
    private const nuint MarkStackCapacity = 4096;

    // Span table entries: the kind in the top two bits, and below them, for a small object span
    // its size class, for a large object's first span its span count, and for the rest of a large
    // object's spans how far back its first span is. 0 is a free span.
    private const uint KindMask = 3u << 30;
    private const uint SmallKind = 1u << 30;
    private const uint LargeKind = 2u << 30;
    private const uint LargeRestKind = 3u << 30;
    /// <summary>What FindFreeSpans returns when there are none.</summary>
    private static nuint NoSpan => ~(nuint)0;

    private static byte* _start;
    private static byte* _end;
    private static byte* _committedEnd;
    /// <summary>The first span: the heap's start, after the metadata.</summary>
    private static byte* _spans;
    private static nuint _spanCount;
    /// <summary>Spans below this are committed (backed by memory).</summary>
    private static nuint _committedSpans;
    /// <summary>No span below this is free.</summary>
    private static nuint _freeSpanHint;
    private static uint* _spanTable;
    /// <summary>For each size class, the spans that have free cells, linked through their headers.</summary>
    private static SmallSpan** _classes;
    private static delegate*<byte*, nuint, bool> _commit;

    private static nuint _liveBytes;
    private static nuint _allocatedSinceCollection;
    private static nuint _collectionThreshold;
    private static nuint _minimumThreshold;

    /// <summary>The header of a span of small objects. The allocated and marked bitmaps follow it.</summary>
    private struct SmallSpan
    {
        public uint CellSize;
        public uint CellCount;
        public uint FreeCount;
        public uint SizeClass;
        public byte* FreeList;
        public SmallSpan* Next;
    }

    /// <summary>The header of a large object, at the start of its first span; the object follows (32 bytes in, aligned as cells are).</summary>
    [StructLayout(LayoutKind.Sequential, Size = 32)]
    private struct LargeObject
    {
        public nuint SpanCount;
        public nuint Size;
        public nuint Marked;
    }

    private const int BitmapWords = 16; // enough for 16 KiB of 16-byte cells
    private static nuint SmallHeaderSize => (nuint)(sizeof(SmallSpan) + 2 * BitmapWords * sizeof(ulong));
    private static ulong* AllocatedBits(SmallSpan* span) => (ulong*)(span + 1);
    private static ulong* MarkBits(SmallSpan* span) => (ulong*)(span + 1) + BitmapWords;

    private static int _allocationForbidden;

    private static delegate*<bool> _lock;
    private static delegate*<bool, void> _unlock;

    /// <summary>
    /// Gives the heap its lock: lock() before allocating or collecting, and unlock(what lock
    /// returned) after, so nothing else touches the heap meanwhile (with threads, the kernel stops
    /// interrupts, so no thread switch or handler sees the heap half-changed). Without one, there
    /// must be one thread.
    /// </summary>
    public static void SetLock(delegate*<bool> lockHeap, delegate*<bool, void> unlockHeap)
    {
        _lock = lockHeap;
        _unlock = unlockHeap;
    }

    internal static bool Lock() => _lock != null && _lock();

    internal static void Unlock(bool locked)
    {
        if (_unlock != null)
            _unlock(locked);
    }

    /// <summary>
    /// Until the guard is disposed, allocating fails fast: for interrupt handlers, which may
    /// interrupt an allocation (and the heap isn't reentrant).
    /// <c>using (Heap.ForbidAllocation()) { ... }</c>.
    /// </summary>
    public static AllocationForbidden ForbidAllocation()
    {
        _allocationForbidden++;
        return default;
    }

    /// <summary>From Heap.ForbidAllocation: disposing it allows allocating again.</summary>
    public readonly ref struct AllocationForbidden
    {
        public void Dispose() => _allocationForbidden--;
    }

    /// <summary>How many bytes of address space the heap has.</summary>
    public static nuint Size => (nuint)(_end - _start);

    /// <summary>How many bytes are backed by memory.</summary>
    public static nuint Committed => (nuint)(_committedEnd - _start);

    /// <summary>
    /// How many bytes objects take: those alive at the last collection, and everything allocated
    /// since (with each allocation rounded up to its size class).
    /// </summary>
    public static nuint Used => _liveBytes + _allocatedSinceCollection;

    /// <summary>
    /// Hands the heap the memory [start, start + size), which must already be usable. Called
    /// once, before anything allocates.
    /// </summary>
    public static void Init(byte* start, nuint size) => Init(start, size, size, null);

    /// <summary>
    /// Hands the heap the address space [start, start + reserved), of which the first committed
    /// bytes are usable. commit(address, size) is called to make more of it usable, at
    /// page-aligned addresses and sizes, and returns false when it can't. Called once, before
    /// anything allocates.
    /// </summary>
    public static void Init(byte* start, nuint reserved, nuint committed, delegate*<byte*, nuint, bool> commit)
    {
        _start = start;
        _end = start + reserved;
        _committedEnd = start + committed;
        _commit = commit;

        // The metadata: the size classes' span lists, the mark stack, then the span table.
        byte* aligned = (byte*)AlignUp((nuint)start, SpanSize);
        nuint spans = aligned < _end ? (nuint)(_end - aligned) / SpanSize : 0;
        nuint metadataSize = (nuint)(SizeClassCount * sizeof(void*)) + MarkStackCapacity * (nuint)sizeof(void*) + spans * sizeof(uint);
        nuint metadataSpans = (metadataSize + SpanSize - 1) / SpanSize;
        if (spans <= metadataSpans || !CommitUpTo(aligned + metadataSpans * SpanSize))
            Environment.FailFast("the heap is too small for its own metadata");
        _classes = (SmallSpan**)aligned;
        GC.MarkStack = (void**)(_classes + SizeClassCount);
        GC.MarkStackCapacity = MarkStackCapacity;
        _spanTable = (uint*)(GC.MarkStack + MarkStackCapacity);
        Zero((byte*)_classes, metadataSize);
        _spans = aligned + metadataSpans * SpanSize;
        _spanCount = spans - metadataSpans;
        _committedSpans = _committedEnd > _spans ? (nuint)(_committedEnd - _spans) / SpanSize : 0;
        if (_committedSpans > _spanCount)
            _committedSpans = _spanCount;

        _minimumThreshold = _spanCount * SpanSize / 4;
        if (_minimumThreshold > 4 * 1024 * 1024)
            _minimumThreshold = 4 * 1024 * 1024;
        _collectionThreshold = _minimumThreshold;
        ThrowHelpers.PreallocateOutOfMemoryException();
    }

    /// <summary>
    /// Returns size bytes of zeroed, 16-byte aligned memory, or null when the heap is full even
    /// after a collection. The caller makes it an object (sets its type) before allocating again.
    /// </summary>
    public static void* Alloc(nuint size)
    {
        if (_allocationForbidden > 0)
            Environment.FailFast("allocating where nothing may allocate (in an interrupt handler?)");
        bool locked = Lock();
        void* memory = AllocLocked(size);
        Unlock(locked);
        return memory;
    }

    private static void* AllocLocked(nuint size)
    {
        size = size == 0 ? 16 : AlignUp(size, 16);
        if (_allocatedSinceCollection + size > _collectionThreshold)
            GC.Collect();

        void* memory = TryAlloc(size, out nuint allocated);
        if (memory == null && GC.CanCollect)
        {
            GC.Collect();
            memory = TryAlloc(size, out allocated);
        }
        if (memory == null)
            return null;
        _allocatedSinceCollection += allocated;
        Zero((byte*)memory, size);
        return memory;
    }

    private static void* TryAlloc(nuint size, out nuint allocated)
    {
        if (size <= MaxSmallSize)
        {
            int sizeClass = SizeClass(size);
            allocated = ClassSize(sizeClass);
            return AllocSmall(sizeClass);
        }
        allocated = AlignUp(size + (nuint)sizeof(LargeObject), SpanSize);
        return AllocLarge(size);
    }

    private static void* AllocSmall(int sizeClass)
    {
        SmallSpan* span = _classes[sizeClass];
        if (span == null)
        {
            span = NewSmallSpan(sizeClass);
            if (span == null)
                return null;
        }
        byte* cell = span->FreeList;
        span->FreeList = *(byte**)cell;
        span->FreeCount--;
        if (span->FreeCount == 0)
            _classes[sizeClass] = span->Next;
        nuint index = (nuint)(cell - ((byte*)span + SmallHeaderSize)) / span->CellSize;
        AllocatedBits(span)[index / 64] |= 1UL << (int)(index % 64);
        return cell;
    }

    /// <summary>A free span made into a span of the size class, all its cells free, at the head of the class's list.</summary>
    private static SmallSpan* NewSmallSpan(int sizeClass)
    {
        nuint index = FindFreeSpans(1);
        if (index == NoSpan)
            return null;
        _spanTable[index] = SmallKind | (uint)sizeClass;

        var span = (SmallSpan*)(_spans + index * SpanSize);
        Zero((byte*)span, SmallHeaderSize);
        span->CellSize = (uint)ClassSize(sizeClass);
        span->CellCount = (uint)((SpanSize - SmallHeaderSize) / span->CellSize);
        span->SizeClass = (uint)sizeClass;
        RebuildFreeList(span);
        span->Next = _classes[sizeClass];
        _classes[sizeClass] = span;
        return span;
    }

    /// <summary>Links the span's cells that aren't allocated into its free list, lowest address first.</summary>
    private static void RebuildFreeList(SmallSpan* span)
    {
        byte* cells = (byte*)span + SmallHeaderSize;
        ulong* allocated = AllocatedBits(span);
        byte* list = null;
        uint free = 0;
        for (nuint i = span->CellCount; i > 0; i--)
        {
            nuint cell = i - 1;
            if ((allocated[cell / 64] & (1UL << (int)(cell % 64))) != 0)
                continue;
            byte* address = cells + cell * span->CellSize;
            *(byte**)address = list;
            list = address;
            free++;
        }
        span->FreeList = list;
        span->FreeCount = free;
    }

    private static void* AllocLarge(nuint size)
    {
        nuint count = (size + (nuint)sizeof(LargeObject) + SpanSize - 1) / SpanSize;
        if (count >= 1u << 30)
            return null;
        nuint index = FindFreeSpans(count);
        if (index == NoSpan)
            return null;
        _spanTable[index] = LargeKind | (uint)count;
        for (nuint i = 1; i < count; i++)
            _spanTable[index + i] = LargeRestKind | (uint)i;

        var header = (LargeObject*)(_spans + index * SpanSize);
        header->SpanCount = count;
        header->Size = size;
        header->Marked = 0;
        return header + 1;
    }

    /// <summary>
    /// The first of count free spans in a row, committing more if needed; NoSpan if
    /// there are none.
    /// </summary>
    private static nuint FindFreeSpans(nuint count)
    {
        nuint run = 0;
        nuint index = _freeSpanHint;
        for (; index < _committedSpans; index++)
        {
            if (_spanTable[index] != 0)
            {
                run = 0;
                continue;
            }
            if (++run == count)
            {
                if (count == 1 && index == _freeSpanHint)
                    _freeSpanHint = index + 1;
                return index + 1 - count;
            }
        }
        // The free spans at the end of the committed ones, and enough uncommitted ones after them.
        nuint first = _committedSpans - run;
        if (first + count > _spanCount)
            return NoSpan;
        nuint end = first + count;
        if (end < _committedSpans + CommitSpans)
            end = _committedSpans + CommitSpans;
        if (end > _spanCount)
            end = _spanCount;
        if (!CommitUpTo(_spans + end * SpanSize))
        {
            // Maybe without the extra.
            end = first + count;
            if (!CommitUpTo(_spans + end * SpanSize))
                return NoSpan;
        }
        _committedSpans = end;
        return first;
    }

    /// <summary>Makes sure the heap is committed up to the address (a span boundary).</summary>
    private static bool CommitUpTo(byte* address)
    {
        if (address <= _committedEnd)
            return true;
        if (_commit == null || address > _end)
            return false;
        if (!_commit(_committedEnd, (nuint)(address - _committedEnd)))
            return false;
        _committedEnd = address;
        return true;
    }

    // The collector's view of the heap.

    /// <summary>
    /// The object the address points into (at its start, or anywhere inside it), or null if it
    /// doesn't point into one: outside the heap, into a free cell, or into a header.
    /// </summary>
    internal static byte* FindObject(void* address)
    {
        byte* p = (byte*)address;
        if (p < _spans || p >= _spans + _committedSpans * SpanSize)
            return null;
        nuint index = (nuint)(p - _spans) / SpanSize;
        uint entry = _spanTable[index];
        switch (entry & KindMask)
        {
            case SmallKind:
            {
                var span = (SmallSpan*)(_spans + index * SpanSize);
                byte* cells = (byte*)span + SmallHeaderSize;
                if (p < cells)
                    return null;
                nuint cell = (nuint)(p - cells) / span->CellSize;
                if (cell >= span->CellCount || (AllocatedBits(span)[cell / 64] & (1UL << (int)(cell % 64))) == 0)
                    return null;
                return cells + cell * span->CellSize;
            }
            case LargeRestKind:
                index -= entry & ~KindMask;
                goto case LargeKind;
            case LargeKind:
            {
                var header = (LargeObject*)(_spans + index * SpanSize);
                byte* start = (byte*)(header + 1);
                return p >= start && p < start + header->Size ? start : null;
            }
            default:
                return null;
        }
    }

    /// <summary>Marks the object (from FindObject) alive; returns false if it already was.</summary>
    internal static bool TryMark(byte* obj)
    {
        nuint index = (nuint)(obj - _spans) / SpanSize;
        uint entry = _spanTable[index];
        if ((entry & KindMask) == SmallKind)
        {
            var span = (SmallSpan*)(_spans + index * SpanSize);
            nuint cell = (nuint)(obj - ((byte*)span + SmallHeaderSize)) / span->CellSize;
            ulong* word = &MarkBits(span)[cell / 64];
            ulong bit = 1UL << (int)(cell % 64);
            if ((*word & bit) != 0)
                return false;
            *word |= bit;
            return true;
        }
        var header = (LargeObject*)obj - 1;
        if (header->Marked != 0)
            return false;
        header->Marked = 1;
        return true;
    }

    /// <summary>Traces every marked object again: after the mark stack overflowed, some of their references may not have been followed.</summary>
    internal static void TraceMarkedObjects()
    {
        for (nuint index = 0; index < _committedSpans; index++)
        {
            uint entry = _spanTable[index];
            switch (entry & KindMask)
            {
                case SmallKind:
                {
                    var span = (SmallSpan*)(_spans + index * SpanSize);
                    ulong* marks = MarkBits(span);
                    for (nuint cell = 0; cell < span->CellCount; cell++)
                    {
                        if ((marks[cell / 64] & (1UL << (int)(cell % 64))) != 0)
                            GC.TraceAndDrain((byte*)span + SmallHeaderSize + cell * span->CellSize);
                    }
                    break;
                }
                case LargeKind:
                {
                    var header = (LargeObject*)(_spans + index * SpanSize);
                    if (header->Marked != 0)
                        GC.TraceAndDrain((byte*)(header + 1));
                    break;
                }
            }
        }
    }

    /// <summary>
    /// Frees every object that isn't marked and clears the marks of the rest, rebuilding the
    /// size classes' span lists. Spans left empty become free.
    /// </summary>
    internal static void Sweep()
    {
        for (int i = 0; i < SizeClassCount; i++)
            _classes[i] = null;
        nuint live = 0;
        _freeSpanHint = _committedSpans;
        for (nuint index = 0; index < _committedSpans; index++)
        {
            uint entry = _spanTable[index];
            switch (entry & KindMask)
            {
                case SmallKind:
                {
                    var span = (SmallSpan*)(_spans + index * SpanSize);
                    ulong* allocated = AllocatedBits(span);
                    ulong* marks = MarkBits(span);
                    nuint liveCells = 0;
                    for (int w = 0; w < BitmapWords; w++)
                    {
                        allocated[w] &= marks[w];
                        marks[w] = 0;
                        liveCells += PopCount(allocated[w]);
                    }
                    if (liveCells == 0)
                    {
                        _spanTable[index] = 0;
                        break;
                    }
                    live += liveCells * span->CellSize;
                    RebuildFreeList(span);
                    if (span->FreeCount > 0)
                    {
                        span->Next = _classes[span->SizeClass];
                        _classes[span->SizeClass] = span;
                    }
                    break;
                }
                case LargeKind:
                {
                    var header = (LargeObject*)(_spans + index * SpanSize);
                    nuint count = header->SpanCount;
                    if (header->Marked != 0)
                    {
                        header->Marked = 0;
                        live += count * SpanSize;
                    }
                    else
                    {
                        for (nuint i = 0; i < count; i++)
                            _spanTable[index + i] = 0;
                    }
                    index += count - 1;
                    break;
                }
            }
        }
        for (nuint index = 0; index < _committedSpans; index++)
        {
            if (_spanTable[index] == 0)
            {
                _freeSpanHint = index;
                break;
            }
        }

        _liveBytes = live;
        _allocatedSinceCollection = 0;
        _collectionThreshold = live > _minimumThreshold ? live : _minimumThreshold;
    }

    /// <summary>The size class for a small size (a multiple of 16, at most MaxSmallSize).</summary>
    private static int SizeClass(nuint size)
    {
        if (size <= 128)
            return (int)(size / 16) - 1;
        // size is in (2^k, 2^(k + 1)]; the classes there are 2^k plus 1 to 4 quarters of 2^k.
        int k = Log2(size - 1);
        nuint step = (nuint)1 << (k - 2);
        nuint quarter = (size - ((nuint)1 << k) + step - 1) / step;
        return 8 + (k - 7) * 4 + (int)quarter - 1;
    }

    /// <summary>The cell size of a size class.</summary>
    private static nuint ClassSize(int sizeClass)
    {
        if (sizeClass < 8)
            return (nuint)(sizeClass + 1) * 16;
        int k = 7 + (sizeClass - 8) / 4;
        nuint quarter = (nuint)((sizeClass - 8) % 4 + 1);
        return ((nuint)1 << k) + quarter * ((nuint)1 << (k - 2));
    }

    private static int Log2(nuint value)
    {
        int log = 0;
        while ((value >>= 1) != 0)
            log++;
        return log;
    }

    private static nuint PopCount(ulong value)
    {
        nuint count = 0;
        while (value != 0)
        {
            value &= value - 1;
            count++;
        }
        return count;
    }

    private static nuint AlignUp(nuint value, nuint alignment) => (value + alignment - 1) & ~(alignment - 1);

    private static void Zero(byte* p, nuint size)
    {
        ulong* words = (ulong*)p;
        for (nuint i = 0; i < size / 8; i++)
            words[i] = 0;
        for (nuint i = size & ~(nuint)7; i < size; i++)
            p[i] = 0;
    }
}
