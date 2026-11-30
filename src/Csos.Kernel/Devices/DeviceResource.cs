using Csos.Kernel.Interrupts;

namespace Csos.Kernel.Devices;

/// <summary>Something a device decodes or raises: a range of memory or I/O port addresses, an interrupt; or a bridge's window, which it passes on to the devices behind it.</summary>
internal abstract class DeviceResource
{
}

/// <summary>A range of physical addresses a device decodes: its registers, or memory such as a framebuffer.</summary>
internal sealed class MemoryResource(ulong start, ulong length, bool prefetchable, bool window = false) : DeviceResource
{
    public ulong Start { get; } = start;
    public ulong Length { get; } = length;
    /// <summary>Reading has no side effects: it may be mapped write-combining, and read ahead.</summary>
    public bool Prefetchable { get; } = prefetchable;
    /// <summary>A bridge's window: addresses it forwards to the devices behind it.</summary>
    public bool Window { get; } = window;

    public override string ToString() =>
        $"{(Window ? "window " : "")}mem 0x{Start:x}-0x{Start + Length - 1:x} ({DeviceResourceText.Size(Length)}{(Prefetchable ? ", prefetchable" : "")})";
}

/// <summary>A range of I/O ports a device decodes.</summary>
internal sealed class IoPortResource(ushort start, ushort length, bool window = false) : DeviceResource
{
    public ushort Start { get; } = start;
    public ushort Length { get; } = length;
    /// <summary>A bridge's window: ports it forwards to the devices behind it.</summary>
    public bool Window { get; } = window;

    public override string ToString() => $"{(Window ? "window " : "")}io 0x{Start:x4}-0x{Start + Length - 1:x4}";
}

/// <summary>The bus numbers behind a bridge.</summary>
internal sealed class BusRangeResource(uint first, uint last) : DeviceResource
{
    public uint First { get; } = first;
    public uint Last { get; } = last;

    public override string ToString() => $"buses {First:x2}-{Last:x2}";
}

/// <summary>
/// An interrupt a device raises: the controller's pin it comes in on (whatever describes the
/// device has worked out which), and how it signals.
/// </summary>
internal sealed class IrqResource(IrqPin pin, IrqConfiguration configuration, bool shared = false) : DeviceResource
{
    public IrqPin Pin { get; } = pin;
    public IrqConfiguration Configuration { get; } = configuration;
    /// <summary>Whether other devices may interrupt on the pin too (a PCI INTx, say).</summary>
    public bool Shared { get; } = shared;

    public override string ToString() => $"irq {Pin.Name} ({Configuration}{(Shared ? ", shared" : "")})";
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
