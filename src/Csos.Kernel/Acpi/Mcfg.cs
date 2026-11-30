using System.Collections.Generic;
using System.Runtime.InteropServices;
using Csos.Kernel.Drivers;
using Csos.Kernel.Pci;

namespace Csos.Kernel.Acpi;

/// <summary>
/// The MCFG (signature "MCFG"): where PCI Express's configuration space is memory-mapped
/// (ECAM), for each PCI segment and range of buses.
/// </summary>
internal static unsafe class Mcfg
{
    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct Header
    {
        public TableHeader Table;
        public ulong Reserved;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct Allocation
    {
        public ulong BaseAddress; // where bus 0 would be, even if StartBus isn't 0
        public ushort Segment;
        public byte StartBus;
        public byte EndBus;
        public uint Reserved;
    }

    /// <summary>The regions the MCFG lists; empty if there's no MCFG.</summary>
    public static List<EcamRegion> Regions { get; } = new();

    private static bool s_initialized;

    /// <summary>The region with the segment's bus; null if there's none.</summary>
    public static EcamRegion RegionFor(ushort segment, byte bus)
    {
        Initialize();
        foreach (var region in Regions)
        {
            if (region.Segment == segment && region.Contains(bus))
                return region;
        }
        return null;
    }

    /// <summary>Reads the MCFG, the first time it's called.</summary>
    public static void Initialize()
    {
        if (s_initialized)
            return;
        s_initialized = true;
        var mcfg = (Header*)Acpi.Find("MCFG");
        if (mcfg == null)
        {
            Serial.WriteLine("csos: mcfg: none");
            return;
        }
        int count = (int)((mcfg->Table.Length - (uint)sizeof(Header)) / (uint)sizeof(Allocation));
        var allocations = (Allocation*)(mcfg + 1);
        for (int i = 0; i < count; i++)
        {
            var a = allocations[i];
            if (a.EndBus < a.StartBus)
                continue;
            Regions.Add(new EcamRegion(a.Segment, a.StartBus, a.EndBus, a.BaseAddress + ((ulong)a.StartBus << 20)));
        }
    }
}
