using System;
using Csos.Kernel.Boot;
using Csos.Kernel.Startup;
using Csos.Kernel.Threading;

namespace Csos.Kernel.Memory;

/// <summary>
/// Physical memory, by 4 KiB frame: which frames are free, kept as a bitmap with one bit per
/// frame (set: in use). The frames are reached through the higher half direct map, where all of
/// physical memory is mapped at a fixed offset.
/// </summary>
/// <remarks>
/// Only the memory map's usable entries start out free. Bootloader-reclaimable memory (Limine's
/// page tables, its responses, the memory map itself) stays in use: the kernel still reads the
/// responses.
/// </remarks>
internal static unsafe class PhysicalMemory
{
    public const ulong FrameSize = 4096;

    private static ulong* s_bitmap;
    /// <summary>The number of frames the bitmap covers: up to the end of the highest usable memory.</summary>
    private static ulong s_frameCount;
    /// <summary>Where the search for a free frame starts: no frame below it is free.</summary>
    private static ulong s_searchStart;
    private static ulong s_freeFrames;
    private static ulong s_hhdmOffset;
    // What guards the bitmap, once there's a heap to create it on (before, nothing else runs).
    private static SpinLock s_lock;

    /// <summary>How many frames are free.</summary>
    public static ulong FreeFrames => s_freeFrames;

    /// <summary>Where physical memory is mapped in the kernel's address space.</summary>
    public static ulong DirectMapOffset => s_hhdmOffset;

    /// <summary>The virtual address, in the direct map, of a physical address.</summary>
    public static void* ToVirtual(ulong physical) => (void*)(physical + s_hhdmOffset);

    /// <summary>
    /// Builds the bitmap from the bootloader's memory map: it goes in the first usable region
    /// big enough to hold it. Halts if there's no memory map or direct map, or no room.
    /// </summary>
    [StartupTask, Provides<PhysicalMemoryReady>]
    public static void Initialize()
    {
        var map = Limine.MemoryMap;
        var hhdm = Limine.Hhdm;
        if (map == null || hhdm == null)
            Panic.Halt("no memory map or direct map from the bootloader");
        s_hhdmOffset = hhdm->Offset;

        ulong end = 0;
        for (ulong i = 0; i < map->EntryCount; i++)
        {
            var entry = map->Entries[i];
            if (entry->Type == MemoryType.Usable && entry->Base + entry->Length > end)
                end = entry->Base + entry->Length;
        }
        s_frameCount = end / FrameSize;
        ulong words = (s_frameCount + 63) / 64;
        ulong bitmapBytes = AlignUp(words * 8, FrameSize);

        ulong bitmapBase = 0;
        for (ulong i = 0; i < map->EntryCount && bitmapBase == 0; i++)
        {
            var entry = map->Entries[i];
            // Not frame 0: a physical address of 0 means "no frame".
            ulong start = entry->Base == 0 ? FrameSize : entry->Base;
            if (entry->Type == MemoryType.Usable && entry->Base + entry->Length >= start + bitmapBytes)
                bitmapBase = start;
        }
        if (bitmapBase == 0)
            Panic.Halt("no usable memory region big enough for the physical memory bitmap");

        // Everything starts in use; then the usable entries are freed, except for the bitmap itself and frame 0.
        s_bitmap = (ulong*)ToVirtual(bitmapBase);
        for (ulong i = 0; i < words; i++)
            s_bitmap[i] = ulong.MaxValue;
        s_searchStart = s_frameCount;
        for (ulong i = 0; i < map->EntryCount; i++)
        {
            var entry = map->Entries[i];
            if (entry->Type == MemoryType.Usable)
                FreeRange(entry->Base, entry->Length);
        }
        MarkUsed(0, 1);
        MarkUsed(bitmapBase / FrameSize, bitmapBytes / FrameSize);

        Log.Write("csos: physical memory: ");
        Log.WriteDecimal(s_freeFrames * FrameSize / (1024 * 1024));
        Log.Write(" MiB free, up to ");
        Log.WriteHex(end);
        Log.Write('\n');
    }

    /// <summary>Has the allocator take a lock from now on: the heap calls this once it's up, before there are threads.</summary>
    public static void EnableLocking() => s_lock = new SpinLock("physical memory");

    private static SpinLock.Scope Lock() => s_lock != null ? s_lock.Lock() : default;

    /// <summary>A free frame's physical address, now in use; 0 if there's none left. Its contents are whatever they were.</summary>
    public static ulong AllocateFrame()
    {
        using var _ = Lock();
        for (ulong word = s_searchStart / 64; word * 64 < s_frameCount; word++)
        {
            ulong bits = s_bitmap[word];
            if (bits == ulong.MaxValue)
                continue;
            int bit = TrailingOnes(bits);
            ulong frame = word * 64 + (ulong)bit;
            if (frame >= s_frameCount)
                break;
            s_bitmap[word] = bits | (1UL << bit);
            s_freeFrames--;
            s_searchStart = frame + 1;
            return frame * FrameSize;
        }
        s_searchStart = s_frameCount;
        return 0;
    }

    /// <summary>A free frame, zeroed; 0 if there's none left.</summary>
    public static ulong AllocateZeroedFrame()
    {
        ulong frame = AllocateFrame();
        if (frame != 0)
        {
            ulong* words = (ulong*)ToVirtual(frame);
            for (int i = 0; i < (int)(FrameSize / 8); i++)
                words[i] = 0;
        }
        return frame;
    }

    /// <summary>
    /// Physically contiguous free frames (for a device to reach by DMA), now in use: the first's
    /// address, a multiple of the alignment (a power of 2; a frame, at least); 0 if there's no
    /// run that long. Their contents are whatever they were.
    /// </summary>
    public static ulong AllocateContiguous(ulong count, ulong alignment = FrameSize)
    {
        if (count == 0)
            return 0;
        using var _ = Lock();
        ulong step = alignment > FrameSize ? alignment / FrameSize : 1;
        ulong runStart = 0, runLength = 0;
        for (ulong frame = s_searchStart; frame < s_frameCount; frame++)
        {
            // A run only starts where it's aligned.
            if (runLength == 0 && frame % step != 0)
                continue;
            if (IsUsed(frame))
            {
                runLength = 0;
                continue;
            }
            if (runLength++ == 0)
                runStart = frame;
            if (runLength == count)
            {
                MarkUsed(runStart, count);
                return runStart * FrameSize;
            }
        }
        return 0;
    }

    /// <summary>Gives back frames from AllocateContiguous.</summary>
    public static void FreeContiguous(ulong physical, ulong count)
    {
        for (ulong i = 0; i < count; i++)
            FreeFrame(physical + i * FrameSize);
    }

    /// <summary>Gives back a frame from AllocateFrame.</summary>
    public static void FreeFrame(ulong physical)
    {
        using var _ = Lock();
        ulong frame = physical / FrameSize;
        if (physical % FrameSize != 0 || frame >= s_frameCount || !IsUsed(frame))
            Panic.Halt("freeing a physical frame that isn't allocated");
        s_bitmap[frame / 64] &= ~(1UL << (int)(frame % 64));
        s_freeFrames++;
        s_searchStart = Math.Min(s_searchStart, frame);
    }

    private static bool IsUsed(ulong frame) => (s_bitmap[frame / 64] & (1UL << (int)(frame % 64))) != 0;

    /// <summary>Frees the whole frames inside [start, start + length).</summary>
    private static void FreeRange(ulong start, ulong length)
    {
        ulong first = AlignUp(start, FrameSize) / FrameSize;
        ulong end = (start + length) / FrameSize;
        for (ulong frame = first; frame < end && frame < s_frameCount; frame++)
        {
            if (!IsUsed(frame))
                continue;
            s_bitmap[frame / 64] &= ~(1UL << (int)(frame % 64));
            s_freeFrames++;
            s_searchStart = Math.Min(s_searchStart, frame);
        }
    }

    private static void MarkUsed(ulong first, ulong count)
    {
        for (ulong frame = first; frame < first + count && frame < s_frameCount; frame++)
        {
            if (IsUsed(frame))
                continue;
            s_bitmap[frame / 64] |= 1UL << (int)(frame % 64);
            s_freeFrames--;
        }
        while (s_searchStart < s_frameCount && IsUsed(s_searchStart))
            s_searchStart++;
    }

    /// <summary>The number of 1 bits at the bottom of the value (it has a 0 somewhere).</summary>
    private static int TrailingOnes(ulong value)
    {
        int count = 0;
        while ((value & 1) != 0)
        {
            value >>= 1;
            count++;
        }
        return count;
    }

    public static ulong AlignUp(ulong value, ulong alignment) => (value + alignment - 1) & ~(alignment - 1);
}
