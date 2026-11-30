using System.Collections.Generic;

namespace Csos.Acpi;

/// <summary>A resource from a resource template (what _CRS and _PRS return): an IRQ, I/O ports, memory, an address space window, a DMA channel.</summary>
public abstract class AcpiResource
{
}

/// <summary>
/// Interrupts: an IRQ descriptor's (legacy ISA IRQs, as a mask) or an Extended Interrupt
/// descriptor's (global system interrupts, in a list).
/// </summary>
public sealed class AcpiInterrupt(uint[] interrupts, bool extended, bool levelTriggered, bool activeLow, bool shared, bool consumer) : AcpiResource
{
    public uint[] Interrupts { get; } = interrupts;
    /// <summary>An Extended Interrupt descriptor's: GSI numbers. Otherwise ISA IRQ numbers.</summary>
    public bool Extended { get; } = extended;
    public bool LevelTriggered { get; } = levelTriggered;
    public bool ActiveLow { get; } = activeLow;
    public bool Shared { get; } = shared;
    /// <summary>The device raises these (rather than passing them on to its children).</summary>
    public bool Consumer { get; } = consumer;

    public override string ToString()
    {
        var numbers = new string[Interrupts.Length];
        for (int i = 0; i < numbers.Length; i++)
            numbers[i] = Interrupts[i].ToString();
        return $"{(Extended ? "gsi" : "irq")} {string.Join(",", numbers)}, {(LevelTriggered ? "level" : "edge")}, active {(ActiveLow ? "low" : "high")}{(Shared ? ", shared" : "")}";
    }
}

/// <summary>I/O ports: a range the base can be in (in _CRS, a single base), and how many.</summary>
public sealed class AcpiIoPorts(ushort minimum, ushort maximum, byte alignment, byte length, bool decodes16Bits) : AcpiResource
{
    public ushort Minimum { get; } = minimum;
    public ushort Maximum { get; } = maximum;
    public byte Alignment { get; } = alignment;
    public byte Length { get; } = length;
    /// <summary>The device decodes 16 address bits (otherwise 10, as ISA cards did).</summary>
    public bool Decodes16Bits { get; } = decodes16Bits;
    public override string ToString() => $"io 0x{Minimum:x4}-0x{Maximum:x4}, {Length} ports";
}

/// <summary>Memory: a range the base can be in (in _CRS, a single base), and how much.</summary>
public sealed class AcpiMemory(ulong minimum, ulong maximum, ulong alignment, ulong length, bool writable) : AcpiResource
{
    public ulong Minimum { get; } = minimum;
    public ulong Maximum { get; } = maximum;
    public ulong Alignment { get; } = alignment;
    public ulong Length { get; } = length;
    public bool Writable { get; } = writable;
    public override string ToString() => $"mem 0x{Minimum:x}-0x{Maximum:x}, 0x{Length:x} bytes";
}

public enum AcpiAddressSpaceType : byte
{
    Memory = 0,
    Io = 1,
    BusNumber = 2,
}

/// <summary>
/// An address space descriptor's (Word, DWord, QWord or Extended): memory, I/O or bus numbers,
/// which a device uses, or (a bridge) produces for the devices behind it, with the translation
/// between its two sides.
/// </summary>
public sealed class AcpiAddressSpace : AcpiResource
{
    public AcpiAddressSpaceType Type { get; init; }
    /// <summary>The device passes the range on to its children (a bridge's window), rather than using it itself.</summary>
    public bool Producer { get; init; }
    public bool MinimumFixed { get; init; }
    public bool MaximumFixed { get; init; }
    /// <summary>The type's own flags: for memory, cacheability (bits 1-2) and whether it's writable (bit 0).</summary>
    public byte TypeFlags { get; init; }
    public ulong Granularity { get; init; }
    public ulong Minimum { get; init; }
    public ulong Maximum { get; init; }
    /// <summary>What to add to an address on the device's side to get one on its parent's.</summary>
    public ulong Translation { get; init; }
    public ulong Length { get; init; }

    /// <summary>Memory the device may prefetch from (cacheability 3).</summary>
    public bool Prefetchable => Type == AcpiAddressSpaceType.Memory && (TypeFlags >> 1 & 3) == 3;

    public override string ToString() =>
        $"{(Producer ? "window" : "uses")} {Type} 0x{Minimum:x}-0x{Maximum:x}, 0x{Length:x}{(Translation != 0 ? $", translated by 0x{Translation:x}" : "")}";
}

/// <summary>DMA channels (ISA's), as a mask.</summary>
public sealed class AcpiDma(byte channels) : AcpiResource
{
    public byte Channels { get; } = channels;
    public override string ToString() => $"dma mask 0x{Channels:x2}";
}

/// <summary>Decodes resource templates (ACPI's small and large resource descriptors).</summary>
public static class AcpiResources
{
    /// <summary>
    /// The template's resources, up to its end tag. Descriptors it doesn't need (vendor ones,
    /// generic registers, GPIO and serial bus connections, dependent-function markers) are
    /// skipped; a template cut short ends where it's cut.
    /// </summary>
    public static List<AcpiResource> Parse(byte[] template)
    {
        var resources = new List<AcpiResource>();
        int i = 0;
        while (i < template.Length)
        {
            byte tag = template[i];
            if ((tag & 0x80) == 0)
            {
                // Small: bits 6-3 say what it is, bits 2-0 how many bytes follow.
                int length = tag & 7;
                int type = tag >> 3 & 0xF;
                if (type == 0x0F) // end tag
                    break;
                if (i + 1 + length > template.Length)
                    break;
                var resource = ParseSmall(template, i + 1, type, length);
                if (resource != null)
                    resources.Add(resource);
                i += 1 + length;
            }
            else
            {
                // Large: the type, then a 16-bit length.
                if (i + 3 > template.Length)
                    break;
                int length = template[i + 1] | template[i + 2] << 8;
                if (i + 3 + length > template.Length)
                    break;
                var resource = ParseLarge(template, i + 3, tag & 0x7F, length);
                if (resource != null)
                    resources.Add(resource);
                i += 3 + length;
            }
        }
        return resources;
    }

    /// <summary>
    /// A resource template with the interrupt in it (for _SRS): an Extended Interrupt
    /// descriptor, or an IRQ descriptor for ISA IRQs; then the end tag (its checksum 0: none).
    /// </summary>
    public static byte[] Encode(AcpiInterrupt interrupt)
    {
        if (interrupt.Extended)
        {
            int count = interrupt.Interrupts.Length;
            var bytes = new byte[3 + 2 + 4 * count + 2];
            bytes[0] = 0x89;
            bytes[1] = (byte)(2 + 4 * count);
            bytes[3] = (byte)((interrupt.Consumer ? 1 : 0) | (interrupt.LevelTriggered ? 0 : 2) | (interrupt.ActiveLow ? 4 : 0) | (interrupt.Shared ? 8 : 0));
            bytes[4] = (byte)count;
            for (int i = 0; i < count; i++)
            {
                uint gsi = interrupt.Interrupts[i];
                bytes[5 + 4 * i] = (byte)gsi;
                bytes[6 + 4 * i] = (byte)(gsi >> 8);
                bytes[7 + 4 * i] = (byte)(gsi >> 16);
                bytes[8 + 4 * i] = (byte)(gsi >> 24);
            }
            bytes[bytes.Length - 2] = 0x79;
            return bytes;
        }
        int mask = 0;
        foreach (uint irq in interrupt.Interrupts)
        {
            if (irq < 16)
                mask |= 1 << (int)irq;
        }
        byte flags = (byte)((interrupt.LevelTriggered ? 0 : 1) | (interrupt.ActiveLow ? 8 : 0) | (interrupt.Shared ? 0x10 : 0));
        return new byte[] { 0x23, (byte)mask, (byte)(mask >> 8), flags, 0x79, 0x00 };
    }

    private static AcpiResource ParseSmall(byte[] t, int p, int type, int length)
    {
        switch (type)
        {
            case 0x04 when length >= 2: // IRQ: a mask, then maybe flags
            {
                int mask = Word(t, p);
                // Without flags: edge-triggered, active high, exclusive.
                byte flags = length >= 3 ? t[p + 2] : (byte)0x01;
                var irqs = new List<uint>();
                for (uint irq = 0; irq < 16; irq++)
                {
                    if ((mask >> (int)irq & 1) != 0)
                        irqs.Add(irq);
                }
                return new AcpiInterrupt(irqs.ToArray(), extended: false, levelTriggered: (flags & 1) == 0,
                    activeLow: (flags & 8) != 0, shared: (flags & 0x10) != 0, consumer: true);
            }
            case 0x05 when length >= 1: // DMA
                return new AcpiDma(t[p]);
            case 0x08 when length >= 7: // I/O: decode, minimum, maximum, alignment, length
                return new AcpiIoPorts((ushort)Word(t, p + 1), (ushort)Word(t, p + 3), t[p + 5], t[p + 6], (t[p] & 1) != 0);
            case 0x09 when length >= 3: // fixed I/O: base (10 bits), length
            {
                ushort start = (ushort)(Word(t, p) & 0x3FF);
                return new AcpiIoPorts(start, start, 1, t[p + 2], decodes16Bits: false);
            }
            default:
                return null;
        }
    }

    private static AcpiResource ParseLarge(byte[] t, int p, int type, int length)
    {
        switch (type)
        {
            case 0x01 when length >= 9: // 24-bit memory: in units of 256 bytes (an alignment of 0 is 64 KiB)
            {
                ulong alignment = (ulong)Word(t, p + 5);
                return new AcpiMemory((ulong)Word(t, p + 1) << 8, ((ulong)Word(t, p + 3) << 8) | 0xFF,
                    alignment == 0 ? 0x10000 : alignment, (ulong)Word(t, p + 7) << 8, (t[p] & 1) != 0);
            }
            case 0x05 when length >= 17: // 32-bit memory
                return new AcpiMemory(DWord(t, p + 1), DWord(t, p + 5), DWord(t, p + 9), DWord(t, p + 13), (t[p] & 1) != 0);
            case 0x06 when length >= 9: // fixed 32-bit memory
            {
                ulong start = DWord(t, p + 1), size = DWord(t, p + 5);
                return new AcpiMemory(start, size == 0 ? start : start + size - 1, 1, size, (t[p] & 1) != 0);
            }
            case 0x07 when length >= 23: // DWord address space
                return Address(t, p, 4);
            case 0x08 when length >= 13: // Word address space
                return Address(t, p, 2);
            case 0x0A when length >= 43: // QWord address space
                return Address(t, p, 8);
            case 0x0B when length >= 53: // extended address space: two more bytes (revision, reserved) before the numbers
                return Address(t, p, 8, skip: 2);
            case 0x09 when length >= 2: // extended interrupt: flags, count, GSIs
            {
                byte flags = t[p];
                int count = t[p + 1];
                if (2 + 4 * count > length)
                    count = (length - 2) / 4;
                var gsis = new uint[count];
                for (int i = 0; i < count; i++)
                    gsis[i] = (uint)DWord(t, p + 2 + 4 * i);
                return new AcpiInterrupt(gsis, extended: true, levelTriggered: (flags & 2) == 0,
                    activeLow: (flags & 4) != 0, shared: (flags & 8) != 0, consumer: (flags & 1) != 0);
            }
            default:
                return null;
        }
    }

    /// <summary>An address space descriptor: type, general flags, type flags, then granularity, minimum, maximum, translation and length, each width bytes.</summary>
    private static AcpiAddressSpace Address(byte[] t, int p, int width, int skip = 0)
    {
        byte general = t[p + 1];
        int q = p + 3 + skip;
        return new AcpiAddressSpace
        {
            Type = (AcpiAddressSpaceType)t[p],
            Producer = (general & 1) == 0,
            MinimumFixed = (general & 4) != 0,
            MaximumFixed = (general & 8) != 0,
            TypeFlags = t[p + 2],
            Granularity = Number(t, q, width),
            Minimum = Number(t, q + width, width),
            Maximum = Number(t, q + 2 * width, width),
            Translation = Number(t, q + 3 * width, width),
            Length = Number(t, q + 4 * width, width),
        };
    }

    private static int Word(byte[] t, int p) => t[p] | t[p + 1] << 8;

    private static ulong DWord(byte[] t, int p) => (ulong)(uint)(t[p] | t[p + 1] << 8 | t[p + 2] << 16 | t[p + 3] << 24);

    private static ulong Number(byte[] t, int p, int width) => width switch
    {
        2 => (ulong)Word(t, p),
        4 => DWord(t, p),
        _ => DWord(t, p) | DWord(t, p + 4) << 32,
    };
}
