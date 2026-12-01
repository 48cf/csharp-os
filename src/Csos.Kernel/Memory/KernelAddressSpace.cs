using System;
using Csos.Kernel.Boot;
using Csos.Kernel.Startup;

namespace Csos.Kernel.Memory;

/// <summary>
/// The kernel's own page tables, replacing the bootloader's. They map:
/// <list type="bullet">
/// <item>the kernel image where it was linked, each section with its own permissions (code
/// read and execute, constants read only, data read and write), but for a guard page below the
/// boot stack;</item>
/// <item>physical memory at the direct map's offset, where Limine had it (so pointers in its
/// responses still work): RAM, the framebuffer (write-combining) and ACPI tables, not executable;</item>
/// <item>the heap, at <see cref="HeapBase"/>, as the heap grows (<see cref="KernelHeap"/>).</item>
/// </list>
/// </summary>
internal static unsafe class KernelAddressSpace
{
    /// <summary>Where the heap's virtual address range starts: far from the direct map and the kernel.</summary>
    public const ulong HeapBase = 0xFFFF_E000_0000_0000;

    /// <summary>The PML4 of the kernel's address space.</summary>
    public static ulong Root { get; private set; }

    /// <summary>Builds the page tables and switches to them. Halts if something's missing or memory runs out.</summary>
    [StartupTask, Requires<PhysicalMemoryReady>, Provides<AddressSpaceReady>]
    public static void Initialize()
    {
        var image = KernelImage.Current;
        var executable = Limine.ExecutableAddress;
        if (executable == null)
            Panic.Halt("the bootloader didn't say where it loaded the kernel");

        Paging.InitializeCpu();
        Root = Paging.NewAddressSpace();
        if (Root == 0)
            Panic.Halt("out of memory for page tables");

        ulong toPhysical = executable->PhysicalBase - executable->VirtualBase;
        MapKernel(image->TextStart, image->TextEnd, toPhysical, PageAccess.Execute);
        MapKernel(image->RodataStart, image->RodataEnd, toPhysical, PageAccess.Read);
        // All of data and bss but the stack's lowest page, its guard.
        MapKernel(image->DataStart, image->StackBottom, toPhysical, PageAccess.Write);
        MapKernel(image->StackBottom + Paging.PageSize, image->DataEnd, toPhysical, PageAccess.Write);
        MapPhysicalMemory();

        Paging.Activate(Root);
        Log.Write("csos: paging: kernel at physical ");
        Log.WriteHex(executable->PhysicalBase);
        Log.Write(", ");
        Log.WriteDecimal(PhysicalMemory.FreeFrames * PhysicalMemory.FrameSize / 1024);
        Log.WriteLine(" KiB free after the page tables");
    }

    /// <summary>
    /// Makes [physical, physical + length) reachable through the direct map, mapping whatever
    /// part of it isn't yet (memory the memory map doesn't list as RAM, such as device
    /// registers and some firmware tables), and returns its address there. Use Uncached for
    /// device registers.
    /// </summary>
    public static void* MapPhysical(ulong physical, ulong length, CacheMode cache)
    {
        ulong offset = PhysicalMemory.DirectMapOffset;
        ulong end = PhysicalMemory.AlignUp(physical + length, Paging.PageSize);
        for (ulong page = physical & ~(Paging.PageSize - 1); page < end; page += Paging.PageSize)
        {
            if (Paging.Translate(Root, page + offset) == ulong.MaxValue && !Paging.Map(Root, page + offset, page, PageAccess.Write, cache))
                Panic.Halt("out of memory for page tables, mapping physical memory");
        }
        return PhysicalMemory.ToVirtual(physical);
    }

    private static void MapKernel(ulong start, ulong end, ulong toPhysical, PageAccess access)
    {
        if (!Paging.MapRange(Root, start, start + toPhysical, end - start, access))
            Panic.Halt("out of memory mapping the kernel");
    }

    /// <summary>
    /// Maps the memory map's entries into the direct map. Entries that aren't page-aligned
    /// (ACPI tables can be) are widened to whole pages; neighbors of the same kind are mapped
    /// as one range, so widened ones don't overlap.
    /// </summary>
    private static void MapPhysicalMemory()
    {
        var map = Limine.MemoryMap;
        ulong rangeStart = 0, rangeEnd = 0;
        CacheMode rangeCache = CacheMode.WriteBack;
        for (ulong i = 0; i <= map->EntryCount; i++)
        {
            ulong start = 0, end = 0;
            CacheMode cache = CacheMode.WriteBack;
            bool mapped = false;
            if (i < map->EntryCount)
            {
                var entry = map->Entries[i];
                mapped = entry->Type is not (MemoryType.Reserved or MemoryType.BadMemory);
                cache = entry->Type == MemoryType.Framebuffer ? CacheMode.WriteCombining : CacheMode.WriteBack;
                start = entry->Base & ~(Paging.PageSize - 1);
                end = PhysicalMemory.AlignUp(entry->Base + entry->Length, Paging.PageSize);
            }
            if (!mapped && i < map->EntryCount)
                continue;

            // Extend the current range, or map it and start a new one.
            if (i < map->EntryCount && rangeEnd != 0 && cache == rangeCache && start <= rangeEnd)
            {
                rangeEnd = Math.Max(rangeEnd, end);
                continue;
            }
            if (rangeEnd != 0)
            {
                // A widened entry can share its first page with the previous range (of another kind).
                if (!Paging.MapRange(Root, rangeStart + PhysicalMemory.DirectMapOffset, rangeStart, rangeEnd - rangeStart, PageAccess.Write, rangeCache))
                    Panic.Halt("out of memory mapping physical memory, or memory map entries overlap");
            }
            start = Math.Max(start, rangeEnd);
            rangeStart = start < end ? start : 0;
            rangeEnd = start < end ? end : 0;
            rangeCache = cache;
        }
    }
}
