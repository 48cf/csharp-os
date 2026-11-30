using Csos.Kernel.Devices;

namespace Csos.Kernel.Pci;

/// <summary>
/// Where PCI functions' interrupt pins (INTA# to INTD#) go: the nearest bus above whose firmware
/// routes its devices' pins says (ACPI's _PRT, a device tree host bridge's interrupt-map). A
/// PCI-to-PCI bridge whose bus has nothing to say passes its devices' pins on as its own,
/// swizzled: device d's pin p is the bridge's pin (p + d) mod 4.
/// </summary>
internal static class PciInterruptRouting
{
    /// <summary>The interrupt of the pin (1 to 4) of the function at the address, on the bus; null if nothing routes it.</summary>
    public static IrqResource Route(PciBus bus, PciAddress address, byte pin)
    {
        if (pin < 1 || pin > 4)
            return null;
        int p = pin - 1;
        for (int depth = 0; depth < 32 && bus != null; depth++)
        {
            if (bus.Firmware != null && bus.Firmware.TryRoute(address, p, out var interrupt))
                return interrupt;
            if (bus.Bridge is not PciFunction bridge)
                return null;
            p = (p + address.Device) % 4;
            address = bridge.Address;
            bus = bus.Upstream;
        }
        return null;
    }
}
