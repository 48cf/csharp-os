using System.Collections.Generic;
using System.Threading;
using Csos.Kernel.Acpi;
using Csos.Kernel.Memory;

namespace Csos.Kernel.Interrupts;

/// <summary>
/// The I/O APICs: each takes some of the global system interrupts (GSIs), the devices' interrupt
/// lines, and sends each to a processor's local APIC as a vector, by its redirection table.
/// </summary>
internal static unsafe class IoApic
{
    private sealed class Chip
    {
        public byte* Registers;
        public uint GsiBase;
        public int Inputs;
    }

    private const int VersionRegister = 1;
    private const uint Masked = 1 << 16, ActiveLow = 1 << 13, LevelTriggered = 1 << 15;

    private static List<Chip> s_chips;

    /// <summary>Maps the MADT's I/O APICs, and masks all their inputs.</summary>
    public static void Initialize()
    {
        s_chips = new List<Chip>();
        foreach (var info in Madt.IoApics)
        {
            var chip = new Chip { Registers = (byte*)KernelAddressSpace.MapPhysical(info.Address, 4096, CacheMode.Uncached), GsiBase = info.GsiBase };
            chip.Inputs = (int)((Read(chip, VersionRegister) >> 16) & 0xFF) + 1;
            for (int i = 0; i < chip.Inputs; i++)
                SetEntry(chip, i, Masked, 0);
            s_chips.Add(chip);
        }
    }

    /// <summary>How many inputs (GSIs) the I/O APICs have in all.</summary>
    public static int InputCount
    {
        get
        {
            int count = 0;
            foreach (var chip in s_chips)
                count += chip.Inputs;
            return count;
        }
    }

    /// <summary>
    /// Sends the ISA IRQ to the vector, on the processor with the APIC ID: through the GSI an
    /// interrupt override in the MADT says, or else the one with its number, edge-triggered and
    /// active high (as ISA IRQs are) unless the override says otherwise.
    /// </summary>
    public static void RouteIsaIrq(int irq, int vector, byte apicId)
    {
        uint gsi = (uint)irq;
        uint flags = 0;
        foreach (var o in Madt.Overrides)
        {
            if (o.Irq != irq)
                continue;
            gsi = o.Gsi;
            if (o.ActiveLow)
                flags |= ActiveLow;
            if (o.LevelTriggered)
                flags |= LevelTriggered;
        }
        var chip = ChipFor(gsi);
        SetEntry(chip, (int)(gsi - chip.GsiBase), flags | (uint)vector, apicId);
    }

    /// <summary>Stops the ISA IRQ.</summary>
    public static void MaskIsaIrq(int irq)
    {
        uint gsi = (uint)irq;
        foreach (var o in Madt.Overrides)
        {
            if (o.Irq == irq)
                gsi = o.Gsi;
        }
        var chip = ChipFor(gsi);
        SetEntry(chip, (int)(gsi - chip.GsiBase), Masked, 0);
    }

    private static Chip ChipFor(uint gsi)
    {
        foreach (var chip in s_chips)
        {
            if (gsi >= chip.GsiBase && gsi < chip.GsiBase + chip.Inputs)
                return chip;
        }
        Panic.Halt("no I/O APIC has the GSI");
        return null;
    }

    /// <summary>Sets an input's redirection entry: low is the vector and flags (fixed delivery, physical destination), the destination its APIC ID.</summary>
    private static void SetEntry(Chip chip, int input, uint low, byte destination)
    {
        // Masked first, so a half-written entry never fires.
        Write(chip, 0x10 + input * 2, Masked);
        Write(chip, 0x11 + input * 2, (uint)destination << 24);
        Write(chip, 0x10 + input * 2, low);
    }

    // The registers are read and written through a window: select one at offset 0, then access it at 0x10.
    private static uint Read(Chip chip, int register)
    {
        Volatile.Write(ref *(uint*)chip.Registers, (uint)register);
        return Volatile.Read(ref *(uint*)(chip.Registers + 0x10));
    }

    private static void Write(Chip chip, int register, uint value)
    {
        Volatile.Write(ref *(uint*)chip.Registers, (uint)register);
        Volatile.Write(ref *(uint*)(chip.Registers + 0x10), value);
    }
}
