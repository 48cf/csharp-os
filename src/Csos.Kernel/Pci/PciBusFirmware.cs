using Csos.Kernel.Devices;

namespace Csos.Kernel.Pci;

/// <summary>
/// What the firmware says about a PCI bus that configuration space doesn't: where its devices'
/// interrupt pins go, and what it describes for its functions. Whatever describes a host bridge
/// (the ACPI namespace, the device tree) gives one for its first bus, and for those behind its
/// PCI-to-PCI bridges it knows about; a bus without one routes nothing itself.
/// </summary>
internal abstract class PciBusFirmware
{
    /// <summary>
    /// Where the pin (0 to 3: INTA# to INTD#) of the device at the address, on this bus, goes:
    /// true if this bus routes its devices' pins, with the interrupt (null if it routes that one
    /// nowhere); false if they go on through the bus's bridge, swizzled.
    /// </summary>
    public abstract bool TryRoute(PciAddress address, int pin, out IrqResource interrupt);

    /// <summary>A function on this bus has been found, and is about to be added to the device tree.</summary>
    public virtual void Found(PciFunction function) { }

    /// <summary>What the firmware says about the bus behind a PCI-to-PCI bridge on this bus; null if nothing.</summary>
    public virtual PciBusFirmware Behind(PciFunction bridge) => null;

    /// <summary>A function on this bus, and whatever's behind it, has been added to the device tree.</summary>
    public virtual void Added(PciFunction function) { }
}

/// <summary>A PCI bus being scanned: the bridge it's behind (a host bridge, or a PCI-to-PCI bridge), what the firmware says about it, and the bus that bridge is on.</summary>
internal sealed class PciBus(Device bridge, PciBusFirmware firmware, PciBus upstream)
{
    public Device Bridge { get; } = bridge;
    public PciBusFirmware Firmware { get; } = firmware;
    /// <summary>The bus the bridge is on; null behind a host bridge.</summary>
    public PciBus Upstream { get; } = upstream;
}
