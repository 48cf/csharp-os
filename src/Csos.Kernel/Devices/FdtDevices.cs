using Csos.Fdt;
using Csos.Kernel.Boot;
using Csos.Kernel.Drivers;
using Csos.Kernel.Memory;

namespace Csos.Kernel.Devices;

/// <summary>The device tree the firmware describes the machine with, when it gives one (on AArch64, instead of ACPI).</summary>
internal static unsafe class FdtDevices
{
    /// <summary>The firmware's device tree; null if it gave none.</summary>
    public static FlattenedDeviceTree Tree { get; private set; }

    /// <summary>Reads the device tree the bootloader passed on, if there's one. Needs the heap.</summary>
    public static void Load()
    {
        var response = Limine.DeviceTree;
        if (response == null || response->Blob == null)
            return;
        uint size = FlattenedDeviceTree.TotalSize(new System.ReadOnlySpan<byte>(response->Blob, 8));
        Tree = FlattenedDeviceTree.Parse(new System.ReadOnlySpan<byte>(response->Blob, (int)size));
    }

    /// <summary>
    /// Logs to the console /chosen names, if it's a UART the kernel can drive (a PL011): from
    /// then on, Serial writes there.
    /// </summary>
    public static void StartConsole()
    {
        var console = Tree?.StdoutNode;
        if (console == null || !console.IsCompatible("arm,pl011"))
            return;
        var registers = console.Registers;
        if (registers.Length == 0)
            return;
        Serial.UsePl011(KernelAddressSpace.MapPhysical(registers[0].Address, registers[0].Size, CacheMode.Uncached));
    }
}
