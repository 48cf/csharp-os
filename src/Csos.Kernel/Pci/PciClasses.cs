namespace Csos.Kernel.Pci;

/// <summary>Names of PCI's class codes and capabilities, for people.</summary>
internal static class PciClasses
{
    public static string Name(byte @class, byte subclass, byte programmingInterface) => (@class, subclass) switch
    {
        (0x01, 0x00) => "SCSI controller",
        (0x01, 0x01) => "IDE controller",
        (0x01, 0x06) => programmingInterface == 0x01 ? "SATA controller (AHCI)" : "SATA controller",
        (0x01, 0x08) => programmingInterface == 0x02 ? "NVMe controller" : "non-volatile memory controller",
        (0x01, _) => "storage controller",
        (0x02, 0x00) => "Ethernet controller",
        (0x02, _) => "network controller",
        (0x03, 0x00) => "VGA controller",
        (0x03, _) => "display controller",
        (0x04, 0x03) => "audio device",
        (0x04, _) => "multimedia controller",
        (0x05, _) => "memory controller",
        (0x06, 0x00) => "host bridge",
        (0x06, 0x01) => "ISA bridge",
        (0x06, 0x04) => "PCI bridge",
        (0x06, _) => "bridge",
        (0x07, 0x00) => "serial controller",
        (0x07, _) => "communication controller",
        (0x08, _) => "system peripheral",
        (0x09, _) => "input device controller",
        (0x0C, 0x03) => programmingInterface switch
        {
            0x00 => "USB controller (UHCI)",
            0x10 => "USB controller (OHCI)",
            0x20 => "USB controller (EHCI)",
            0x30 => "USB controller (xHCI)",
            _ => "USB controller",
        },
        (0x0C, 0x05) => "SMBus controller",
        (0x0C, _) => "serial bus controller",
        (0xFF, _) => "unassigned class",
        _ => $"class {@class:x2}:{subclass:x2}",
    };

    public static string CapabilityName(PciCapability capability) => capability.Extended
        ? capability.Id switch
        {
            0x01 => "AER",
            0x02 => "VC",
            0x03 => "serial-number",
            0x0B => "vendor-ext",
            0x0D => "ACS",
            0x0E => "ARI",
            0x10 => "SR-IOV",
            0x15 => "resizable-BAR",
            _ => $"ext-{capability.Id:x2}",
        }
        : capability.Id switch
        {
            0x01 => "PM",
            0x05 => "MSI",
            0x09 => "vendor",
            0x0D => "subsystem",
            0x10 => "PCIe",
            0x11 => "MSI-X",
            0x12 => "SATA",
            0x13 => "AF",
            _ => $"cap-{capability.Id:x2}",
        };
}
