namespace Csos.Kernel.Devices;

/// <summary>Something a device decodes or raises: a range of memory or I/O port addresses.</summary>
internal abstract class DeviceResource
{
}

/// <summary>A range of physical addresses a device decodes: its registers, or memory such as a framebuffer.</summary>
internal sealed class MemoryResource(ulong start, ulong length, bool prefetchable) : DeviceResource
{
    public ulong Start { get; } = start;
    public ulong Length { get; } = length;
    /// <summary>Reading has no side effects: it may be mapped write-combining, and read ahead.</summary>
    public bool Prefetchable { get; } = prefetchable;

    public override string ToString() =>
        $"mem 0x{Start:x}-0x{Start + Length - 1:x} ({DeviceResourceText.Size(Length)}{(Prefetchable ? ", prefetchable" : "")})";
}

/// <summary>A range of I/O ports a device decodes.</summary>
internal sealed class IoPortResource(ushort start, ushort length) : DeviceResource
{
    public ushort Start { get; } = start;
    public ushort Length { get; } = length;

    public override string ToString() => $"io 0x{Start:x4}-0x{Start + Length - 1:x4}";
}

internal static class DeviceResourceText
{
    /// <summary>A size in the largest unit it's a whole number of: "16 MiB", "256 B".</summary>
    public static string Size(ulong bytes)
    {
        if (bytes >= 1UL << 30 && bytes % (1UL << 30) == 0)
            return $"{bytes >> 30} GiB";
        if (bytes >= 1UL << 20 && bytes % (1UL << 20) == 0)
            return $"{bytes >> 20} MiB";
        if (bytes >= 1UL << 10 && bytes % (1UL << 10) == 0)
            return $"{bytes >> 10} KiB";
        return $"{bytes} B";
    }
}
