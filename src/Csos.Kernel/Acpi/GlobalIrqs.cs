using System.Collections.Generic;
using Csos.Kernel.Drivers;
using Csos.Kernel.Interrupts;

namespace Csos.Kernel.Acpi;

/// <summary>
/// The machine's interrupt lines by global system interrupt (GSI) number, as ACPI numbers them,
/// and the controllers the MADT describes that they're the pins of: the I/O APICs, each taking
/// the GSIs from its base on, or else the 8259s, whose inputs are GSIs 0 to 15. The ISA IRQs are
/// GSIs too, maybe not the ones with their numbers.
/// </summary>
internal static class GlobalIrqs
{
    private const int PitIrq = 0, PcPitInput = 2;

    private static readonly Dictionary<uint, IrqPin> s_pins = new();

    /// <summary>Whether interrupts come through the APICs (rather than the 8259s).</summary>
    public static bool UsingApic { get; private set; }

    /// <summary>
    /// Starts the interrupt controllers, every line masked until a driver configures and
    /// subscribes to its pin, and says where the ISA IRQs come in. Without allowApic, the 8259s
    /// even if there are APICs (the noapic command line option).
    /// </summary>
    public static void Start(bool allowApic)
    {
        // The 8259s are remapped either way, so anything they might still send lands clear of the CPU's exceptions.
        Pic.RemapAndMask();
        if (!allowApic || !Madt.Available || Madt.IoApics.Count == 0)
        {
            Lapic.Disable();
            var pins = Pic.Start();
            for (int irq = 0; irq < pins.Length; irq++)
            {
                s_pins[(uint)irq] = pins[irq];
                IsaIrqs.Register(irq, pins[irq], new IrqConfiguration(TriggerMode.Edge, Polarity.High));
            }
            Serial.WriteLine("csos: interrupts: no APICs, using the 8259 PICs");
            return;
        }

        Lapic.Initialize(Madt.LocalApicAddress, Madt.NmiPin);
        int inputs = 0;
        foreach (var info in Madt.IoApics)
        {
            var chip = new IoApic(info.Id, info.Address);
            for (int i = 0; i < chip.Pins.Length; i++)
                s_pins[info.GsiBase + (uint)i] = chip.Pins[i];
            inputs += chip.Pins.Length;
        }
        UsingApic = true;
        RegisterIsaIrqs();
        Serial.WriteLine($"csos: interrupts: local APIC {Lapic.ApicId}, {Madt.IoApics.Count} I/O APIC with {inputs} inputs");
    }

    /// <summary>The line with the GSI number; null if no controller has it.</summary>
    public static IrqPin TryGet(uint gsi) => s_pins.TryGetValue(gsi, out var pin) ? pin : null;

    /// <summary>
    /// Each ISA IRQ is the GSI with its number, edge-triggered and active high, unless the MADT
    /// has an override for it (which describes the wiring to the I/O APICs).
    /// </summary>
    private static void RegisterIsaIrqs()
    {
        for (int irq = 0; irq < 16; irq++)
        {
            uint gsi = (uint)irq;
            var trigger = TriggerMode.Edge;
            var polarity = Polarity.High;
            bool overridden = false;
            foreach (var o in Madt.Overrides)
            {
                if (o.Irq != irq)
                    continue;
                overridden = true;
                gsi = o.Gsi;
                if (o.LevelTriggered)
                    trigger = TriggerMode.Level;
                if (o.ActiveLow)
                    polarity = Polarity.Low;
            }
            if (TryGet(gsi) is { } pin)
                IsaIrqs.Register(irq, pin, new IrqConfiguration(trigger, polarity));
            if (irq == PitIrq && !overridden && TryGet(PcPitInput) is { } pcPin)
                IsaIrqs.RegisterUnstated(irq, pcPin);
        }
    }
}
