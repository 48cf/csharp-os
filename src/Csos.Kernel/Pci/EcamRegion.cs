using System.Threading;
using Csos.Kernel.Memory;

namespace Csos.Kernel.Pci;

/// <summary>
/// PCI Express's memory-mapped configuration space (ECAM) for a range of buses in a segment:
/// 4 KiB per function, 1 MiB per bus. A bus's megabyte gets mapped (uncached) the first time
/// it's used.
/// </summary>
internal sealed unsafe class EcamRegion
{
    private readonly bool[] _mapped;

    /// <param name="physicalBase">Where StartBus's configuration space is.</param>
    public EcamRegion(ushort segment, byte startBus, byte endBus, ulong physicalBase)
    {
        Segment = segment;
        StartBus = startBus;
        EndBus = endBus;
        PhysicalBase = physicalBase;
        _mapped = new bool[endBus - startBus + 1];
    }

    public ushort Segment { get; }
    public byte StartBus { get; }
    public byte EndBus { get; }
    public ulong PhysicalBase { get; }

    public bool Contains(byte bus) => bus >= StartBus && bus <= EndBus;

    /// <summary>The function's 4 KiB of configuration space, mapped.</summary>
    public byte* Function(byte bus, int device, int function)
    {
        int index = bus - StartBus;
        ulong busBase = PhysicalBase + ((ulong)index << 20);
        if (!_mapped[index])
        {
            KernelAddressSpace.MapPhysical(busBase, 1 << 20, CacheMode.Uncached);
            _mapped[index] = true;
        }
        return (byte*)PhysicalMemory.ToVirtual(busBase + ((ulong)device << 15) + ((ulong)function << 12));
    }

    public override string ToString() => $"segment {Segment}, buses {StartBus:x2}-{EndBus:x2}, at 0x{PhysicalBase:x}";
}

/// <summary>Reads and writes configuration space registers, at their own width (writing a narrower one mustn't touch its neighbors, which may clear on write).</summary>
internal static unsafe class ConfigSpace
{
    public static byte Read8(byte* config, int offset) => Volatile.Read(ref *(config + offset));
    public static ushort Read16(byte* config, int offset) => Volatile.Read(ref *(ushort*)(config + offset));
    public static uint Read32(byte* config, int offset) => Volatile.Read(ref *(uint*)(config + offset));
    public static void Write8(byte* config, int offset, byte value) => Volatile.Write(ref *(config + offset), value);
    public static void Write16(byte* config, int offset, ushort value) => Volatile.Write(ref *(ushort*)(config + offset), value);
    public static void Write32(byte* config, int offset, uint value) => Volatile.Write(ref *(uint*)(config + offset), value);
}
