using System;

namespace Csos.Kernel.Interrupts;

/// <summary>
/// The PC's ISA IRQs (0 to 15: the PIT's, the keyboard's, ...): the pin each comes in on, and how
/// it signals, as the firmware says they're wired (the 8259s' inputs, or the I/O APICs').
/// </summary>
internal static class IsaIrqs
{
    private static readonly (IrqPin Pin, IrqConfiguration Configuration)[] s_irqs = new (IrqPin, IrqConfiguration)[16];
    private static readonly IrqPin[] s_unstated = new IrqPin[16];

    /// <summary>Makes the pin where the IRQ comes in, signaling as the configuration says (the firmware's description of the machine calls this).</summary>
    public static void Register(int irq, IrqPin pin, IrqConfiguration configuration) => s_irqs[irq] = (pin, configuration);

    /// <summary>
    /// Says where a PC would wire the IRQ, where that's not where the firmware says: some machines
    /// (QEMU's microvm) wire the PIT to the I/O APIC's pin 2, as PCs do, without saying so.
    /// </summary>
    public static void RegisterUnstated(int irq, IrqPin pin) => s_unstated[irq] = pin;

    /// <summary>The pin the IRQ comes in on, and how it signals; throws if nothing has said.</summary>
    public static (IrqPin Pin, IrqConfiguration Configuration) Get(int irq) =>
        TryGet(irq, out var pin, out var configuration) ? (pin, configuration)
        : throw new ArgumentOutOfRangeException(nameof(irq), $"nothing says where ISA IRQ {irq} comes in");

    /// <summary>The pin the IRQ comes in on, and how it signals; false if nothing has said.</summary>
    public static bool TryGet(int irq, out IrqPin pin, out IrqConfiguration configuration)
    {
        (pin, configuration) = irq >= 0 && irq < 16 ? s_irqs[irq] : default;
        return pin != null;
    }

    /// <summary>Where a PC would wire the IRQ, if that's not where the firmware says; null if it's the same.</summary>
    public static IrqPin Unstated(int irq) => s_unstated[irq];
}
