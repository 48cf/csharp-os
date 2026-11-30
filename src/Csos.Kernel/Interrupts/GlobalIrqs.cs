using Csos.Kernel.Acpi;

namespace Csos.Kernel.Interrupts;

/// <summary>
/// The machine's interrupt lines by global system interrupt (GSI) number, as ACPI numbers them:
/// each is some controller's IRQ pin. And the old ISA IRQs, which are GSIs too, maybe not the
/// ones with their numbers.
/// </summary>
internal static class GlobalIrqs
{
    private static readonly System.Collections.Generic.Dictionary<uint, IrqPin> s_pins = new();

    /// <summary>Makes the pin the line with the GSI number (controllers call this as they start).</summary>
    public static void Register(uint gsi, IrqPin pin) => s_pins[gsi] = pin;

    /// <summary>The line with the GSI number; throws if there's none.</summary>
    public static IrqPin Get(uint gsi) =>
        s_pins.TryGetValue(gsi, out var pin) ? pin : throw new System.ArgumentOutOfRangeException(nameof(gsi), $"no interrupt controller has GSI {gsi}");

    /// <summary>
    /// The pin the ISA IRQ comes in on, and how it signals: the GSI with its number,
    /// edge-triggered and active high, unless the MADT has an override for it (which describes
    /// the wiring to the I/O APICs: with the 8259s, IRQ n is their input n).
    /// </summary>
    public static (IrqPin Pin, IrqConfiguration Configuration) Isa(int irq)
    {
        uint gsi = (uint)irq;
        var trigger = TriggerMode.Edge;
        var polarity = Polarity.High;
        if (!InterruptControllers.UsingApic)
            return (Get(gsi), new IrqConfiguration(trigger, polarity));
        foreach (var o in Madt.Overrides)
        {
            if (o.Irq != irq)
                continue;
            gsi = o.Gsi;
            if (o.LevelTriggered)
                trigger = TriggerMode.Level;
            if (o.ActiveLow)
                polarity = Polarity.Low;
        }
        return (Get(gsi), new IrqConfiguration(trigger, polarity));
    }
}
