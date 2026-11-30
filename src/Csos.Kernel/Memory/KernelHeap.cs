using Csos.Kernel.Drivers;
using Csos.Runtime;

namespace Csos.Kernel.Memory;

/// <summary>
/// Gives the runtime's heap (what new allocates from) its memory: a range of the kernel's
/// address space as big as physical memory, at KernelAddressSpace.HeapBase, backed with frames
/// as the heap grows into it.
/// </summary>
internal static unsafe class KernelHeap
{
    public static void Initialize()
    {
        // Address space is free: reserve as much as there's memory, so memory runs out first.
        ulong reserved = PhysicalMemory.AlignUp(PhysicalMemory.FreeFrames * PhysicalMemory.FrameSize, Paging.LargePageSize);
        Heap.Init((byte*)KernelAddressSpace.HeapBase, (nuint)reserved, 0, &Commit);
        Serial.Write("csos: heap: ");
        Serial.WriteDecimal(reserved / (1024 * 1024));
        Serial.Write(" MiB reserved at ");
        Serial.WriteHex(KernelAddressSpace.HeapBase);
        Serial.Write('\n');
    }

    /// <summary>Backs [address, address + size) with frames. On running out, gives back what it took.</summary>
    private static bool Commit(byte* address, nuint size)
    {
        ulong start = (ulong)address;
        for (ulong offset = 0; offset < size; offset += Paging.PageSize)
        {
            ulong frame = PhysicalMemory.AllocateFrame();
            if (frame != 0 && Paging.Map(KernelAddressSpace.Root, start + offset, frame, PageAccess.Write))
                continue;
            if (frame != 0)
                PhysicalMemory.FreeFrame(frame);
            for (ulong undo = 0; undo < offset; undo += Paging.PageSize)
                PhysicalMemory.FreeFrame(Paging.Unmap(KernelAddressSpace.Root, start + undo));
            return false;
        }
        return true;
    }
}
