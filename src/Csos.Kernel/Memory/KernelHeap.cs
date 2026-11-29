using Csos.Kernel.Boot;
using Csos.Kernel.Drivers;
using Csos.Runtime;

namespace Csos.Kernel.Memory;

/// <summary>Gives the runtime's heap (what new allocates from) memory from the bootloader's memory map.</summary>
internal static unsafe class KernelHeap
{
    /// <summary>
    /// Makes the largest usable region of physical memory the heap, through the higher half
    /// direct map (where Limine maps all usable memory). Returns false if the bootloader gave no
    /// memory map, direct map, or usable memory.
    /// </summary>
    public static bool Initialize()
    {
        var map = Limine.MemoryMap;
        var hhdm = Limine.Hhdm;
        if (map == null || hhdm == null)
        {
            Serial.WriteLine("csos: no memory map or direct map from the bootloader");
            return false;
        }

        MemoryMapEntry* largest = null;
        for (ulong i = 0; i < map->EntryCount; i++)
        {
            var entry = map->Entries[i];
            if (entry->Type == MemoryType.Usable && (largest == null || entry->Length > largest->Length))
                largest = entry;
        }
        if (largest == null)
        {
            Serial.WriteLine("csos: no usable memory");
            return false;
        }

        // Usable regions are page-aligned, so the heap gets the 16-byte alignment it needs.
        Heap.Init((byte*)(largest->Base + hhdm->Offset), (nuint)largest->Length);

        Serial.Write("csos: heap: ");
        Serial.WriteDecimal(largest->Length / (1024 * 1024));
        Serial.Write(" MiB at physical ");
        Serial.WriteHex(largest->Base);
        Serial.Write('\n');
        return true;
    }
}
