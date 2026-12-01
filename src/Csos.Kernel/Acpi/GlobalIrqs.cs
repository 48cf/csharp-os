using System.Collections.Generic;
using Csos.Kernel.Interrupts;
using Csos.Kernel.Startup;
using static Csos.Hardware.Architecture;

namespace Csos.Kernel.Acpi;

/// <summary>
/// The machine's interrupt lines by global system interrupt (GSI) number, as ACPI numbers them,
/// and the controllers the MADT describes that they're the pins of: the I/O APICs, each taking
/// the GSIs from its base on. The ISA IRQs are GSIs too, maybe not the ones with their numbers.
/// The 8259s are only ever masked: csos needs the APICs.
/// </summary>
internal static class GlobalIrqs
{
    private const int PitIrq = 0, PcPitInput = 2;

    private static readonly Dictionary<uint, IrqPin> s_pins = new();

    /// <summary>
    /// Starts the interrupt controllers, every line masked until a driver configures and
    /// subscribes to its pin, and says where the ISA IRQs come in. Stops the kernel if the MADT
    /// describes no I/O APIC.
    /// </summary>
    [StartupTask(X86_64), Requires<MadtRead>, Requires<InterruptVectorsReady>, Requires<BootProcessorReady>, Provides<InterruptControllersReady>]
    public static void Start()
    {
        // Remapped, so anything they might still send lands clear of the CPU's exceptions.
        Pic.RemapAndMask();
        if (!Madt.Available || Madt.IoApics.Count == 0)
            Panic.Halt("interrupts: no local and I/O APICs (in the MADT), which csos needs");

        Lapic.Initialize(Madt.LocalApicAddress, Madt.NmiPin);
        int inputs = 0;
        foreach (var info in Madt.IoApics)
        {
            var chip = new IoApic(info.Id, info.Address);
            for (int i = 0; i < chip.Pins.Length; i++)
                s_pins[info.GsiBase + (uint)i] = chip.Pins[i];
            inputs += chip.Pins.Length;
        }
        RegisterIsaIrqs();
        Log.WriteLine($"csos: interrupts: local APIC {Lapic.ApicId}, {Madt.IoApics.Count} I/O APIC with {inputs} inputs");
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
