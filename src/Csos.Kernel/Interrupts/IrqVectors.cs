using Csos.Hardware;
using Csos.Kernel.Processors;
using Csos.Kernel.Threading;
using Csos.Runtime;

namespace Csos.Kernel.Interrupts;

/// <summary>
/// Which IRQ pin each interrupt vector belongs to, on each processor: a vector only means
/// something on the processor it's delivered to, so each has its own, from AllocatedBase to
/// AllocatedEnd. Controllers that let vectors be chosen (the I/O APIC, messages to the local APIC)
/// allocate them here, on the processor the pin's interrupts go to. Idt.Dispatch raises the pin
/// of a vector that has one, on the processor it came in on.
/// </summary>
/// <remarks>
/// A pin keeps the vector it's given on a processor: asked for one there again, it gets the same.
/// So sending a pin back where it was costs nothing, and an interrupt still on its way to the
/// processor it was sent to before still finds it. Vectors are never freed.
/// </remarks>
internal static unsafe class IrqVectors
{
    /// <summary>Where the 8259s, masked, are remapped to: IRQ n would be vector 32 + n.</summary>
    public const int LegacyBase = 32;
    /// <summary>Where allocated vectors start, past the 8259s' and the kernel's own (the local APIC timer's is 0x30).</summary>
    public const int AllocatedBase = 0x40;
    /// <summary>Where they end: 0xF0 and up are the kernel's (0xF0 the inter-processor interrupt's) and the local APIC's (error, spurious).</summary>
    public const int AllocatedEnd = 0xF0;

    // Each processor's, made before its interrupts come in (in a handler nothing may allocate).
    [ProcessorStatic] private static IrqPin[] s_pins;
    private static SpinLock s_lock;

    /// <summary>The boot processor's, before any interrupt comes in.</summary>
    public static void Initialize()
    {
        s_lock = new SpinLock("irq vectors");
        s_pins = new IrqPin[256];
    }

    /// <summary>Another processor's, before it starts.</summary>
    public static void InitializeProcessor(Processor processor) => ProcessorStatics.On(processor.Block, ref s_pins) = new IrqPin[256];

    /// <summary>
    /// A vector of the pin's on the processor: the one it already has there, else the preferred
    /// one if that's free, else any free one.
    /// </summary>
    public static int Allocate(IrqPin pin, Processor processor, int preferred = -1)
    {
        using var _ = s_lock.LockDisablingInterrupts();
        var pins = ProcessorStatics.On(processor.Block, ref s_pins);
        int free = -1;
        for (int vector = AllocatedBase; vector < AllocatedEnd; vector++)
        {
            if (pins[vector] == pin)
                return vector;
            if (pins[vector] == null && (free < 0 || vector == preferred))
                free = vector;
        }
        if (free < 0)
            Panic.Halt($"out of interrupt vectors for IRQ pins on {processor}");
        pins[free] = pin;
        return free;
    }

    /// <summary>The pin the vector belongs to on this processor, or null.</summary>
    public static IrqPin PinFor(int vector) => s_pins[vector];
}
