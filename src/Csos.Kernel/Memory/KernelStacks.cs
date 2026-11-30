using System;
using Csos.Kernel.Interrupts;

namespace Csos.Kernel.Memory;

/// <summary>
/// The kernel threads' stacks: each in a slot of its own in the kernel's address space, at
/// <see cref="Base"/>, mapped from the slot's top down as far as the stack is big, with the page
/// below it left unmapped as a guard (overflowing the stack faults there rather than overwriting
/// whatever's below).
/// </summary>
internal static unsafe class KernelStacks
{
    /// <summary>Where the slots start: between the direct map and the heap.</summary>
    public const ulong Base = 0xFFFF_D000_0000_0000;

    /// <summary>How far apart the slots are: as big as a stack can be, guard page included.</summary>
    public const ulong SlotSize = 1024 * 1024;

    /// <summary>How big a stack can be.</summary>
    public const ulong MaxSize = SlotSize - Paging.PageSize;

    private const int SlotCount = 4096;

    // Which slots are taken (set bits). Fixed in size, so freeing a stack allocates nothing.
    private static readonly ulong[] s_taken = new ulong[SlotCount / 64];

    /// <summary>
    /// Maps a stack of at least the size (rounded up to pages), and returns its top (its bottom is
    /// top - size). Throws OutOfMemoryException if there's no memory or slot for it.
    /// </summary>
    public static ulong Allocate(ulong size)
    {
        if (size == 0 || size > MaxSize)
            throw new ArgumentOutOfRangeException(nameof(size));
        size = PhysicalMemory.AlignUp(size, Paging.PageSize);
        using var _ = InterruptState.Disable();
        int slot = TakeSlot();
        if (slot < 0)
            throw new OutOfMemoryException();
        ulong top = Base + (ulong)(slot + 1) * SlotSize;
        for (ulong page = top - size; page < top; page += Paging.PageSize)
        {
            ulong frame = PhysicalMemory.AllocateFrame();
            if (frame != 0 && Paging.Map(KernelAddressSpace.Root, page, frame, PageAccess.Write))
                continue;
            if (frame != 0)
                PhysicalMemory.FreeFrame(frame);
            Unmap(top - size, page);
            s_taken[slot / 64] &= ~(1UL << (slot % 64));
            throw new OutOfMemoryException();
        }
        return top;
    }

    /// <summary>Unmaps the stack Allocate returned the top of, and frees its memory and slot. Allocates nothing.</summary>
    public static void Free(ulong top, ulong size)
    {
        size = PhysicalMemory.AlignUp(size, Paging.PageSize);
        int slot = (int)((top - Base) / SlotSize) - 1;
        using var _ = InterruptState.Disable();
        Unmap(top - size, top);
        s_taken[slot / 64] &= ~(1UL << (slot % 64));
    }

    /// <summary>Whether the address is in a stack's guard page (or an unmapped part of its slot): a stack overflow, if it faulted.</summary>
    public static bool IsGuard(ulong address) =>
        address >= Base && address < Base + SlotCount * SlotSize && Paging.Translate(KernelAddressSpace.Root, address) == ulong.MaxValue;

    private static int TakeSlot()
    {
        for (int word = 0; word < s_taken.Length; word++)
        {
            ulong bits = s_taken[word];
            if (bits == ulong.MaxValue)
                continue;
            int bit = 0;
            while ((bits & (1UL << bit)) != 0)
                bit++;
            s_taken[word] = bits | (1UL << bit);
            return word * 64 + bit;
        }
        return -1;
    }

    private static void Unmap(ulong start, ulong end)
    {
        for (ulong page = start; page < end; page += Paging.PageSize)
        {
            ulong frame = Paging.Unmap(KernelAddressSpace.Root, page);
            if (frame != 0)
                PhysicalMemory.FreeFrame(frame);
        }
    }
}
