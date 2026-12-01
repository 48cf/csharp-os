using Csos.Kernel.Interrupts;
using Csos.Kernel.Startup;
using Csos.Kernel.Threading;
using Csos.Runtime;

namespace Csos.Kernel.Memory;

/// <summary>
/// Gives the runtime's heap (what new allocates from) its memory: a range of the kernel's
/// address space as big as physical memory, at KernelAddressSpace.HeapBase, backed with frames
/// as the heap grows into it.
/// </summary>
internal static unsafe class KernelHeap
{
    [StartupTask, Requires<PhysicalMemoryReady>, Requires<AddressSpaceReady>, Provides<HeapReady>]
    public static void Initialize()
    {
        // Address space is free: reserve as much as there's memory, so memory runs out first.
        ulong reserved = PhysicalMemory.AlignUp(PhysicalMemory.FreeFrames * PhysicalMemory.FrameSize, Paging.LargePageSize);
        Heap.Init((byte*)KernelAddressSpace.HeapBase, (nuint)reserved, 0, &Commit);
        // There's a heap to create locks on now: the heap's own (with interrupts disabled while
        // it's held, so a collection runs uninterrupted), and what it takes as it grows.
        s_lock = new SpinLock("heap");
        Heap.SetLock(&Lock, &Unlock);
        InterruptState.Initialize();
        PhysicalMemory.EnableLocking();
        Paging.EnableLocking();
        Log.EnableLocking();
        Log.Write("csos: heap: ");
        Log.WriteDecimal(reserved / (1024 * 1024));
        Log.Write(" MiB reserved at ");
        Log.WriteHex(KernelAddressSpace.HeapBase);
        Log.Write('\n');
    }

    private static SpinLock s_lock;

    private static bool Lock() => s_lock.EnterDisablingInterrupts();

    private static void Unlock(bool interruptsWereEnabled) => s_lock.ExitRestoringInterrupts(interruptsWereEnabled);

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
