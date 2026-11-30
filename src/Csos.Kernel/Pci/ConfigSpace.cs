using System.Collections.Generic;
using System.Threading;
using Csos.Hardware;
using Csos.Hardware.X64;

namespace Csos.Kernel.Pci;

/// <summary>
/// Reads and writes configuration space registers: in a function's mapped configuration space,
/// at their own width (writing a narrower one mustn't touch its neighbors, which may clear on
/// write); or by the function's address, through the ECAM region with its bus, or else (on
/// x86-64, for segment 0) the legacy mechanism, ports 0xCF8 and 0xCFC.
/// </summary>
internal static unsafe class ConfigSpace
{
    private static readonly List<EcamRegion> s_regions = new();

    public static byte Read8(byte* config, int offset) => Volatile.Read(ref *(config + offset));
    public static ushort Read16(byte* config, int offset) => Volatile.Read(ref *(ushort*)(config + offset));
    public static uint Read32(byte* config, int offset) => Volatile.Read(ref *(uint*)(config + offset));
    public static void Write8(byte* config, int offset, byte value) => Volatile.Write(ref *(config + offset), value);
    public static void Write16(byte* config, int offset, ushort value) => Volatile.Write(ref *(ushort*)(config + offset), value);
    public static void Write32(byte* config, int offset, uint value) => Volatile.Write(ref *(uint*)(config + offset), value);

    /// <summary>Makes the region where its buses' configuration space is (the firmware says where: the MCFG, a host bridge's reg).</summary>
    public static void AddRegion(EcamRegion region)
    {
        if (!s_regions.Contains(region))
            s_regions.Add(region);
    }

    /// <summary>The ECAM region with the segment's bus; null if there's none.</summary>
    public static EcamRegion RegionFor(ushort segment, byte bus)
    {
        foreach (var region in s_regions)
        {
            if (region.Segment == segment && region.Contains(bus))
                return region;
        }
        return null;
    }

    /// <summary>The register (1, 2 or 4 bytes wide) of the function at the address; all ones if it can't be reached.</summary>
    public static uint Read(PciAddress function, int offset, int width)
    {
        if (RegionFor(function.Segment, function.Bus) is { } region)
        {
            byte* config = region.Function(function.Bus, function.Device, function.Function);
            return width switch
            {
                1 => Read8(config, offset),
                2 => Read16(config, offset),
                _ => Read32(config, offset),
            };
        }
        if (!Arch.IsX86_64 || !SelectLegacy(function, offset))
            return uint.MaxValue >> (32 - 8 * width);
        ushort data = (ushort)(LegacyData + (offset & 3));
        return width switch
        {
            1 => Port.In8(data),
            2 => Port.In16(data),
            _ => Port.In32(data),
        };
    }

    /// <summary>Writes the register (1, 2 or 4 bytes wide) of the function at the address; nothing if it can't be reached.</summary>
    public static void Write(PciAddress function, int offset, int width, uint value)
    {
        if (RegionFor(function.Segment, function.Bus) is { } region)
        {
            byte* config = region.Function(function.Bus, function.Device, function.Function);
            switch (width)
            {
                case 1: Write8(config, offset, (byte)value); break;
                case 2: Write16(config, offset, (ushort)value); break;
                default: Write32(config, offset, value); break;
            }
            return;
        }
        if (!Arch.IsX86_64 || !SelectLegacy(function, offset))
            return;
        ushort data = (ushort)(LegacyData + (offset & 3));
        switch (width)
        {
            case 1: Port.Out8(data, (byte)value); break;
            case 2: Port.Out16(data, (ushort)value); break;
            default: Port.Out32(data, value); break;
        }
    }

    private const ushort LegacyAddress = 0xCF8, LegacyData = 0xCFC;

    /// <summary>Points the legacy mechanism at the register; false if it can't reach it (past segment 0, or the first 256 bytes); x86-64 only.</summary>
    private static bool SelectLegacy(PciAddress function, int offset)
    {
        if (function.Segment != 0 || offset >= 256)
            return false;
        Port.Out32(LegacyAddress, 0x8000_0000u | (uint)function.Bus << 16 | (uint)function.Device << 11 | (uint)function.Function << 8 | (uint)(offset & 0xFC));
        return true;
    }
}
