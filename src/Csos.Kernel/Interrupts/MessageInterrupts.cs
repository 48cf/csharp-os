namespace Csos.Kernel.Interrupts;

/// <summary>
/// An interrupt controller that takes a write to an address as an interrupt (x86's local APIC,
/// say): a device that signals with messages (PCI's MSI and MSI-X) writes the data it's given to
/// the address it's given, instead of asserting a line.
/// </summary>
internal interface IMessageInterruptController
{
    /// <summary>A message of its own for the pin: where to write it, and what. The controller raises the pin when it arrives.</summary>
    (ulong Address, uint Data) Allocate(IrqPin pin);

    /// <summary>Ends the interrupt of the message with the data, once it's been handled.</summary>
    void EndOfInterrupt(uint data);
}

/// <summary>Where devices' messages go: the controller that takes them, if there's one.</summary>
internal static class MessageInterrupts
{
    /// <summary>The controller that takes messages; null if none does (x86's 8259s don't).</summary>
    public static IMessageInterruptController Controller { get; set; }
}
