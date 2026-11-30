using System;
using System.Threading.Tasks;
using Csos.Hardware;
using Csos.Kernel.Acpi;
using Csos.Kernel.Devices;
using Csos.Kernel.Drivers;
using Csos.Kernel.Pci;
using Csos.Kernel.Tasks;
using Csos.Kernel.Virtio;

namespace Csos.Kernel;

// The device tree, and checks of it: apart from the rest of Program, which is unsafe, since await isn't allowed in unsafe code.
internal static partial class Program
{
    /// <summary>
    /// Builds the device tree from what the firmware describes the machine with: its device tree,
    /// if it gave one, or else the ACPI namespace and the PCI buses under its host bridges (or,
    /// without it, the MCFG's). Starts the drivers that match, and prints it.
    /// </summary>
    private static void StartDevices()
    {
        DeviceTree.Initialize();
        CheckDeviceTree();
        if (Arch.IsX86_64)
        {
            DeviceTree.Register(new Ps2KeyboardDriver());
            DeviceTree.Register(new Ps2MouseDriver());
        }
        DeviceTree.Register(new VirtioEntropyDriver());
        DeviceTree.Register(new VirtioBlockDriver());
        if (FdtDevices.Tree != null)
        {
            FdtDevices.Enumerate();
            Serial.WriteLine($"csos: devices: {FdtDevices.Devices} from the device tree, {PciEnumerator.Functions} PCI functions");
        }
        else
        {
            Aml.Initialize();
            if (Aml.Interpreter != null)
                AcpiEnumerator.Enumerate(Aml.Interpreter);
            PciEnumerator.EnumerateUnclaimed();
            Serial.WriteLine($"csos: devices: {AcpiEnumerator.Devices} from ACPI, {PciEnumerator.Functions} PCI functions");
            if (Mcfg.Regions.Count > 0 && PciEnumerator.Functions == 0)
                Panic.Halt("pci: the MCFG lists configuration space, but no function is there");
        }
        EventLoop.Run(DeviceTree.WhenStarted());
        DeviceTree.Print();
        foreach (var disk in VirtioBlockDriver.Disks)
            EventLoop.Run(CheckDiskAsync(disk));
        if (Arch.IsX86_64 && !Keyboard.Started)
        {
            bool started = Keyboard.StartLegacy();
            Serial.WriteLine($"csos: keyboard: none in the device tree; {(started ? "using the usual PS/2 ports" : "no PS/2 controller at the usual ports either")}");
        }
    }

    /// <summary>
    /// Reads the disk's first sector (make's test disk starts with a line saying what it is),
    /// writes the next two and reads them back, unless it's read-only: QEMU's drive is a
    /// snapshot, so the image doesn't change.
    /// </summary>
    private static async Task CheckDiskAsync(VirtioBlockDevice disk)
    {
        byte[] first = await disk.ReadAsync(0, 1);
        int length = 0;
        while (length < 64 && first[length] >= 0x20 && first[length] < 0x7F)
            length++;
        var chars = new char[length];
        for (int i = 0; i < length; i++)
            chars[i] = (char)first[i];
        if (disk.ReadOnly)
        {
            Serial.WriteLine($"csos: virtio-blk: {disk.Device.Transport.Device.Name}: sector 0 says \"{new string(chars)}\"; it's read-only, so nothing's written");
            return;
        }
        var pattern = new byte[VirtioBlockDevice.SectorSize * 2];
        for (int i = 0; i < pattern.Length; i++)
            pattern[i] = (byte)(i * 7 + 3);
        await disk.WriteAsync(1, pattern);
        await disk.FlushAsync();
        byte[] back = await disk.ReadAsync(1, 2);
        int differing = 0;
        for (int i = 0; i < pattern.Length; i++)
        {
            if (back[i] != pattern[i])
                differing++;
        }
        Serial.WriteLine($"csos: virtio-blk: {disk.Device.Transport.Device.Name}: sector 0 says \"{new string(chars)}\"; sectors 1-2 read back {(differing == 0 ? "as written" : $"with {differing} bytes wrong")}");
        if (differing != 0)
            Panic.Halt("virtio-blk: what was written didn't read back");
    }

    /// <summary>A device no hardware is behind, to check what the tree does with drivers.</summary>
    private sealed class CheckDevice(string name) : Device
    {
        public override string Name => name;
    }

    /// <summary>Starts the check device with its name, after a turn of the event loop; or fails to.</summary>
    private sealed class CheckDriver(string device, bool fail) : Driver<CheckDevice>
    {
        public override string Name => "check-" + device;

        protected override bool Matches(CheckDevice candidate) => candidate.Name == device;

        protected override async Task StartAsync(CheckDevice target)
        {
            await Task.Yield();
            if (fail)
                throw new InvalidOperationException("on purpose");
        }
    }

    /// <summary>
    /// Binds drivers to devices under a parent outside the tree (so they're not printed with
    /// it): one starts, one fails to, and one has no driver.
    /// </summary>
    private static void CheckDeviceTree()
    {
        DeviceTree.Register(new CheckDriver("will-start", fail: false));
        DeviceTree.Register(new CheckDriver("will-fail", fail: true));
        var parent = new CheckDevice("checks");
        var starts = new CheckDevice("will-start");
        var fails = new CheckDevice("will-fail");
        var unmatched = new CheckDevice("unmatched");
        DeviceTree.Add(parent, starts);
        DeviceTree.Add(parent, fails);
        DeviceTree.Add(parent, unmatched);
        bool starting = starts.State == DeviceState.Starting && fails.State == DeviceState.Starting;
        EventLoop.Run(DeviceTree.WhenStarted());
        Serial.WriteLine($"csos: devices: starting {starting}, started {starts.State}, failed {fails.State} ({fails.Failure?.Message}), unmatched {unmatched.State}");
        if (!starting || starts.State != DeviceState.Started || fails.State != DeviceState.Failed || unmatched.State != DeviceState.Unbound
            || unmatched.Driver != null || parent.Children.Count != 3 || starts.Parent != parent)
            Panic.Halt("devices: drivers weren't bound and started as they should be");
    }
}
