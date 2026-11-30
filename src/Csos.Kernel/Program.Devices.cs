using System;
using System.Threading.Tasks;
using Csos.Kernel.Acpi;
using Csos.Kernel.Devices;
using Csos.Kernel.Drivers;
using Csos.Kernel.Pci;
using Csos.Kernel.Tasks;

namespace Csos.Kernel;

// The device tree, and checks of it: apart from the rest of Program, which is unsafe, since await isn't allowed in unsafe code.
internal static partial class Program
{
    /// <summary>
    /// Builds the device tree, from the ACPI namespace and the PCI buses under its host bridges
    /// (or, without it, the MCFG's), starts the drivers that match, and prints it.
    /// </summary>
    private static void StartDevices()
    {
        DeviceTree.Initialize();
        CheckDeviceTree();
        DeviceTree.Register(new Ps2KeyboardDriver());
        Aml.Initialize();
        if (Aml.Interpreter != null)
            AcpiEnumerator.Enumerate(Aml.Interpreter);
        PciEnumerator.EnumerateUnclaimed();
        Serial.WriteLine($"csos: devices: {AcpiEnumerator.Devices} from ACPI, {PciEnumerator.Functions} PCI functions");
        if (Mcfg.Regions.Count > 0 && PciEnumerator.Functions == 0)
            Panic.Halt("pci: the MCFG lists configuration space, but no function is there");
        EventLoop.Run(DeviceTree.WhenStarted());
        DeviceTree.Print();
        if (!Keyboard.Started)
        {
            bool started = Keyboard.StartLegacy();
            Serial.WriteLine($"csos: keyboard: none in the device tree; {(started ? "using the usual PS/2 ports" : "no PS/2 controller at the usual ports either")}");
        }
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
