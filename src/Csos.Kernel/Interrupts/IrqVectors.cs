namespace Csos.Kernel.Interrupts;

/// <summary>
/// Which IRQ pin each interrupt vector belongs to: controllers that let vectors be chosen (the
/// I/O APIC) allocate them here, and the 8259s take their fixed ones. Idt.Dispatch raises the
/// pin of a vector that has one.
/// </summary>
internal static class IrqVectors
{
    /// <summary>The 8259s' vectors: IRQ n is vector 32 + n.</summary>
    public const int LegacyBase = 32;
    /// <summary>Where allocated vectors start, past the 8259s' and the kernel's own (the local APIC timer's is 0x30).</summary>
    public const int AllocatedBase = 0x40;
    /// <summary>Where they end: 0xF0 and up are the kernel's (0xF0 the inter-processor interrupt's) and the local APIC's (error, spurious).</summary>
    public const int AllocatedEnd = 0xF0;

    // Made by Initialize rather than a static initializer, which would run (and allocate) on
    // first use: in an interrupt handler, where nothing may allocate.
    private static IrqPin[] s_pins;
    private static int s_next = AllocatedBase;

    /// <summary>Before any interrupt comes in.</summary>
    public static void Initialize() => s_pins = new IrqPin[256];

    /// <summary>A free vector, now the pin's.</summary>
    public static int Allocate(IrqPin pin)
    {
        if (s_next == AllocatedEnd)
            Panic.Halt("out of interrupt vectors for IRQ pins");
        int vector = s_next++;
        s_pins[vector] = pin;
        return vector;
    }

    /// <summary>Gives the pin a fixed vector.</summary>
    public static void Link(int vector, IrqPin pin) => s_pins[vector] = pin;

    /// <summary>The pin the vector belongs to, or null.</summary>
    public static IrqPin PinFor(int vector) => s_pins[vector];
}
