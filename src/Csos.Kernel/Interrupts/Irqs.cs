using Csos.Kernel.Acpi;
using Csos.Kernel.Drivers;

namespace Csos.Kernel.Interrupts;

/// <summary>
/// Devices' interrupts, whichever controllers deliver them: the local and I/O APICs if the MADT
/// describes them, otherwise the 8259 PICs. ISA IRQ n is vector 32 + n either way.
/// </summary>
internal static class Irqs
{
    public const int FirstVector = Pic.FirstVector;

    /// <summary>Whether interrupts come through the APICs (rather than the 8259s).</summary>
    public static bool UsingApic { get; private set; }

    /// <summary>Picks the controllers and sets them up, every IRQ masked. Needs the MADT (Madt.Initialize) if there is one.</summary>
    public static void Initialize()
    {
        // The 8259s are remapped either way, so anything they still send lands clear of the CPU's exceptions.
        Pic.Initialize();
        if (Madt.Available && Madt.IoApics.Count > 0)
        {
            Pic.MaskAll();
            Lapic.Initialize();
            IoApic.Initialize();
            UsingApic = true;
            Serial.WriteLine($"csos: interrupts: local APIC {Lapic.ApicId}, {Madt.IoApics.Count} I/O APIC with {IoApic.InputCount} inputs");
        }
        else
        {
            Serial.WriteLine("csos: interrupts: no APICs, using the 8259 PICs");
        }
    }

    /// <summary>Has the ISA IRQ call the handler, and lets it through.</summary>
    public static void Enable(int irq, InterruptHandler handler)
    {
        Idt.Register(FirstVector + irq, handler);
        if (UsingApic)
            IoApic.RouteIsaIrq(irq, FirstVector + irq, Lapic.ApicId);
        else
            Pic.Unmask(irq);
    }

    /// <summary>Stops the ISA IRQ, and its handler.</summary>
    public static void Disable(int irq)
    {
        if (UsingApic)
            IoApic.MaskIsaIrq(irq);
        else
            Pic.Mask(irq);
        Idt.Register(FirstVector + irq, null);
    }

    /// <summary>Acknowledges the vector's interrupt, after its handler, if it came from a controller.</summary>
    public static void EndOfInterrupt(int vector)
    {
        if (!UsingApic)
            Pic.EndOfInterrupt(vector);
        else if (vector >= 32 && vector != Lapic.SpuriousVector)
            Lapic.EndOfInterrupt();
    }
}
