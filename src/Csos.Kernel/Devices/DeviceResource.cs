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
/// An interrupt a device raises: ACPI's way, an ISA IRQ (which the MADT may wire to another GSI,
/// signaling another way) or a global system interrupt, signaling as the configuration says; or
/// a controller's pin itself, as a device tree interrupt resolves to.
/// </summary>
internal sealed class IrqResource : DeviceResource
{
    private readonly IrqPin _pin;

    public IrqResource(uint number, bool isa, IrqConfiguration configuration, bool shared)
    {
        Number = number;
        IsIsa = isa;
        Configuration = configuration;
        Shared = shared;
    }

    /// <summary>The interrupt that comes in on the pin, signaling as the configuration says.</summary>
    public IrqResource(IrqPin pin, IrqConfiguration configuration)
    {
        _pin = pin;
        Configuration = configuration;
    }

    /// <summary>The GSI or ISA IRQ number (ACPI's), or 0 for a pin.</summary>
    public uint Number { get; }
    public bool IsIsa { get; }
    public IrqConfiguration Configuration { get; }
    public bool Shared { get; }

    /// <summary>The pin it comes in on, and how to configure it.</summary>
    public (IrqPin Pin, IrqConfiguration Configuration) Resolve() =>
        _pin != null ? (_pin, Configuration)
        : IsIsa ? GlobalIrqs.Isa((int)Number)
        : (GlobalIrqs.Get(Number), Configuration);

    public override string ToString() =>
        _pin != null ? $"irq {_pin.Name} ({Configuration})"
        : IsIsa ? $"irq {Number} (ISA)"
        : $"gsi {Number} ({Configuration}{(Shared ? ", shared" : "")})";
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
