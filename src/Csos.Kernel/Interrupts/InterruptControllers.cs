using Csos.Kernel.Acpi;
using Csos.Kernel.Drivers;

namespace Csos.Kernel.Interrupts;

/// <summary>Starts the interrupt controllers the machine has: the local and I/O APICs the MADT describes, or else the 8259s.</summary>
internal static class InterruptControllers
{
    /// <summary>Whether interrupts come through the APICs (rather than the 8259s).</summary>
    public static bool UsingApic { get; private set; }

    /// <summary>
    /// Starts them, every line masked until a driver configures and subscribes to its pin
    /// (GlobalIrqs). Without allowApic, the 8259s even if there are APICs (the noapic command line option).
    /// </summary>
    public static void Initialize(bool allowApic = true)
    {
        // The 8259s are remapped either way, so anything they might still send lands clear of the CPU's exceptions.
        Pic.RemapAndMask();
        if (allowApic && Madt.Available && Madt.IoApics.Count > 0)
        {
            Lapic.Initialize();
            int inputs = IoApic.StartAll();
            UsingApic = true;
            Serial.WriteLine($"csos: interrupts: local APIC {Lapic.ApicId}, {Madt.IoApics.Count} I/O APIC with {inputs} inputs");
        }
        else
        {
            Lapic.Disable();
            Pic.RegisterPins();
            Serial.WriteLine("csos: interrupts: no APICs, using the 8259 PICs");
        }
    }
}
