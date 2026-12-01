using System.Collections.Generic;
using System.Runtime.InteropServices;
using Csos.Kernel.Startup;
using static Csos.Hardware.Architecture;

namespace Csos.Kernel.Acpi;

/// <summary>An I/O APIC: where its registers are, and the first global system interrupt (GSI) its inputs are.</summary>
internal sealed class IoApicInfo(byte id, ulong address, uint gsiBase)
{
    public byte Id { get; } = id;
    public ulong Address { get; } = address;
    public uint GsiBase { get; } = gsiBase;
}

/// <summary>
/// An ISA IRQ that isn't wired to the GSI with its number, or not edge-triggered and active
/// high as ISA IRQs are (the PIT's IRQ 0 is usually GSI 2).
/// </summary>
internal sealed class InterruptOverride(byte irq, uint gsi, bool activeLow, bool levelTriggered)
{
    public byte Irq { get; } = irq;
    public uint Gsi { get; } = gsi;
    public bool ActiveLow { get; } = activeLow;
    public bool LevelTriggered { get; } = levelTriggered;
}

/// <summary>
/// The MADT (multiple APIC description table, signature "APIC"): the processors' local APICs,
/// the I/O APICs, and how the ISA IRQs are wired to them.
/// </summary>
internal static unsafe class Madt
{
    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct Header
    {
        public TableHeader Table;
        public uint LocalApicAddress;
        public uint Flags; // bit 0: there are 8259 PICs too
    }

    /// <summary>Whether the machine has a MADT (otherwise it has no APICs).</summary>
    public static bool Available { get; private set; }
    /// <summary>The local APICs' registers' physical address (the same for every processor).</summary>
    public static ulong LocalApicAddress { get; private set; }
    /// <summary>The APIC IDs of the processors that are enabled, or could be.</summary>
    public static List<byte> Processors { get; } = new();
    public static List<IoApicInfo> IoApics { get; } = new();
    public static List<InterruptOverride> Overrides { get; } = new();
    /// <summary>Which local APIC pin (LINT0 or LINT1) gets NMIs, from the firmware; -1 if it doesn't say.</summary>
    public static int NmiPin { get; private set; } = -1;

    [StartupTask(X86_64), Requires<AcpiTablesFound>, Provides<MadtRead>]
    public static void Initialize()
    {
        var madt = (Header*)Acpi.Find("APIC");
        if (madt == null)
        {
            Log.WriteLine("csos: madt: none");
            return;
        }
        LocalApicAddress = madt->LocalApicAddress;
        byte* entry = (byte*)(madt + 1);
        byte* end = (byte*)madt + madt->Table.Length;
        while (entry + 2 <= end && entry[1] >= 2)
        {
            switch (entry[0])
            {
                case 0: // a processor's local APIC: processor ID, APIC ID, flags (enabled, online capable)
                    if ((*(uint*)(entry + 4) & 3) != 0)
                        Processors.Add(entry[3]);
                    break;
                case 1: // an I/O APIC: ID, reserved, address, GSI base
                    IoApics.Add(new IoApicInfo(entry[2], *(uint*)(entry + 4), *(uint*)(entry + 8)));
                    break;
                case 2: // an interrupt source override: bus (0, ISA), source IRQ, GSI, flags
                    ushort flags = *(ushort*)(entry + 8);
                    Overrides.Add(new InterruptOverride(entry[3], *(uint*)(entry + 4), (flags & 3) == 3, ((flags >> 2) & 3) == 3));
                    break;
                case 4: // a local APIC NMI: processor ID (0xFF: all), flags, LINT pin
                    if (entry[2] == 0xFF || NmiPin < 0)
                        NmiPin = entry[5];
                    break;
                case 5: // a 64-bit local APIC address, overriding the header's
                    LocalApicAddress = *(ulong*)(entry + 4);
                    break;
            }
            entry += entry[1];
        }
        Available = true;
        Log.WriteLine($"csos: madt: {Processors.Count} processors, {IoApics.Count} I/O APICs, {Overrides.Count} interrupt overrides, local APICs at 0x{LocalApicAddress:X}");
    }
}
