using System;
using System.Threading.Tasks;
using Csos.Hardware;
using Csos.Kernel.Acpi;
using Csos.Kernel.Devices;
using Csos.Kernel.Drivers;
using Csos.Kernel.Drivers.Usb;
using Csos.Kernel.Drivers.Virtio;
using Csos.Kernel.Drivers.Xhci;
using Csos.Kernel.Fdt;
using Csos.Kernel.Pci;
using Csos.Kernel.Scsi;
using Csos.Kernel.Startup;
using Csos.Kernel.Tasks;

namespace Csos.Kernel;

// The device tree, and checks of it: apart from the rest of Program, which is unsafe, since await isn't allowed in unsafe code.
internal static partial class Program
{
    /// <summary>
    /// Builds the device tree from what the firmware describes the machine with: its device tree,
    /// if it gave one, or else the ACPI namespace and the PCI buses under its host bridges (or,
    /// without it, the MCFG's). Starts the drivers that match, and prints it.
    /// </summary>
    [StartupTask, Requires<EventLoopReady>, Requires<InterruptControllersReady>, Requires<ClockReady>, Requires<ProcessorsStarted>, Provides<DevicesStarted>]
    internal static void StartDevices()
    {
        DeviceTree.Initialize();
        if (Arch.IsX86_64)
        {
            DeviceTree.Register(new Ps2KeyboardDriver());
            DeviceTree.Register(new Ps2MouseDriver());
        }
        DeviceTree.Register(new Ns16550Driver());
        DeviceTree.Register(new VirtioEntropyDriver());
        DeviceTree.Register(new VirtioBlockDriver());
        DeviceTree.Register(new VirtioInputDriver());
        DeviceTree.Register(new VirtioNetworkDriver());
        DeviceTree.Register(new XhciDriver());
        DeviceTree.Register(new UsbHidDriver());
        DeviceTree.Register(new UsbMassStorageDriver());
        DeviceTree.Register(new ScsiDiskDriver());
        if (FdtDevices.Tree != null)
        {
            FdtDevices.Enumerate();
            Log.WriteLine($"csos: devices: {FdtDevices.Devices} from the device tree, {PciEnumerator.Functions} PCI functions");
        }
        else
        {
            Aml.Initialize();
            if (Aml.Interpreter != null)
                AcpiEnumerator.Enumerate(Aml.Interpreter);
            AcpiEnumerator.AddUnclaimedHostBridges();
            Log.WriteLine($"csos: devices: {AcpiEnumerator.Devices} from ACPI, {PciEnumerator.Functions} PCI functions");
            if (Mcfg.Regions.Count > 0 && PciEnumerator.Functions == 0)
                Panic.Halt("pci: the MCFG lists configuration space, but no function is there");
        }
        EventLoop.Main.Run(DeviceTree.WhenStarted());
        DeviceTree.Print();
    }
}
