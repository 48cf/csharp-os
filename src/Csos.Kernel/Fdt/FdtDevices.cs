using System;
using System.Collections.Generic;
using Csos.Fdt;
using Csos.Kernel.Boot;
using Csos.Kernel.Devices;
using Csos.Kernel.Drivers;
using Csos.Kernel.Interrupts;
using Csos.Kernel.Memory;
using Csos.Kernel.Pci;
using Csos.Kernel.Startup;

namespace Csos.Kernel.Fdt;

/// <summary>
/// The driver of an interrupt controller the device tree describes: it says which of its pins
/// an interrupt specifier for it (in its binding's format) names, and how it's to be configured.
/// </summary>
internal interface IFdtInterruptController
{
    /// <summary>The pin the specifier names, and how to configure it; a null pin if it names none (a context firmware keeps for itself).</summary>
    (IrqPin Pin, IrqConfiguration Configuration) Translate(uint[] specifier);
}

/// <summary>A device the firmware's device tree describes: a node, which drivers match by what it's compatible with.</summary>
internal sealed class FdtDevice(FdtNode node) : Device
{
    public FdtNode Node { get; } = node;

    /// <summary>"pl011@9000000".</summary>
    public override string Name => Node.Name;

    /// <summary>What it's compatible with: "arm,pl011 arm,primecell".</summary>
    public override string Description => string.Join(" ", Node.Compatible);

    /// <summary>Whether it's compatible with the ID.</summary>
    public override bool HasId(string id) => Node.IsCompatible(id);
}

/// <summary>
/// What the device tree says about a host bridge's first bus: its interrupt-map routes the pins
/// of the functions on its buses (those behind bridges swizzled up to it), matched by the
/// function's unit address (its bus, device and function, in phys.hi) and the pin (1 to 4).
/// </summary>
internal sealed class FdtPciBus(FdtNode node) : PciBusFirmware
{
    public override bool TryRoute(PciAddress address, int pin, out IrqResource interrupt)
    {
        interrupt = null;
        uint unit = (uint)address.Bus << 16 | (uint)address.Device << 11 | (uint)address.Function << 8;
        try
        {
            var (irqPin, configuration) = FdtDevices.Resolve(FdtInterrupts.Map(node, [unit, 0, 0], [(uint)pin + 1]));
            if (irqPin != null)
                interrupt = new IrqResource(irqPin, configuration);
        }
        catch (FdtException e)
        {
            Log.WriteLine($"csos: pci: {address}'s interrupt can't be routed: {e.Message}");
        }
        return true;
    }
}

/// <summary>The device tree the firmware describes the machine with, when it gives one (on AArch64, instead of ACPI).</summary>
internal static unsafe class FdtDevices
{
    private static readonly Dictionary<FdtNode, IFdtInterruptController> s_interruptControllers = new();

    /// <summary>The firmware's device tree; null if it gave none.</summary>
    public static FlattenedDeviceTree Tree { get; private set; }

    /// <summary>How many devices Enumerate added (PCI functions aside).</summary>
    public static int Devices { get; private set; }

    /// <summary>
    /// Adds the device tree's devices to the kernel's: the root's nodes that are compatible with
    /// something and enabled, and, the same way, the nodes on simple buses among them (buses whose
    /// children need nothing from them to be reached). A PCI host bridge (pci-host-ecam-generic)
    /// becomes one, whose buses are scanned. The interrupt controllers' drivers must be registered
    /// already: devices' interrupts are resolved to pins as they're added.
    /// </summary>
    public static void Enumerate()
    {
        foreach (var node in Tree.Root.Children)
            Add(node, DeviceTree.Root);
    }

    private static void Add(FdtNode node, Device parent)
    {
        if (!node.IsEnabled || !node.HasProperty("compatible"))
            return;
        if (node.IsCompatible("pci-host-ecam-generic"))
        {
            AddPciHostBridge(node, parent);
            return;
        }
        var device = new FdtDevice(node);
        AddResources(device, node);
        DeviceTree.Add(parent, device);
        Devices++;
        if (node.IsCompatible("simple-bus") || node.IsCompatible("simple-mfd") || node.IsCompatible("arm,amba-bus"))
        {
            foreach (var child in node.Children)
                Add(child, device);
        }
    }

    /// <summary>The node's registers, as the CPU addresses them, and its interrupts, as the pins they come in on.</summary>
    private static void AddResources(Device device, FdtNode node)
    {
        try
        {
            foreach (var register in node.Registers)
                device.AddResource(new MemoryResource(register.Address, register.Size, prefetchable: false));
        }
        catch (FdtException e)
        {
            Log.WriteLine($"csos: fdt: {node.Path}'s registers: {e.Message}");
        }
        FdtInterrupt[] interrupts;
        try
        {
            interrupts = FdtInterrupts.Of(node);
        }
        catch (FdtException e)
        {
            Log.WriteLine($"csos: fdt: {node.Path}'s interrupts: {e.Message}");
            return;
        }
        foreach (var interrupt in interrupts)
        {
            // An interrupt controller with no driver (a GIC's ITS, an interrupt nobody takes) leaves it out.
            if (!s_interruptControllers.ContainsKey(interrupt.Controller))
                continue;
            var (pin, configuration) = Resolve(interrupt);
            if (pin != null)
                device.AddResource(new IrqResource(pin, configuration));
        }
    }

    /// <summary>
    /// A PCI host bridge the generic ECAM binding describes: its configuration space (reg) for
    /// its buses (bus-range), in its segment (linux,pci-domain), and the windows its ranges map
    /// from the CPU's addresses to its bus's; its functions' INTx go through its interrupt-map.
    /// </summary>
    private static void AddPciHostBridge(FdtNode node, Device parent)
    {
        var registers = node.Registers;
        if (registers.Length == 0)
        {
            Log.WriteLine($"csos: fdt: {node.Path} has no configuration space");
            return;
        }
        uint[] buses = node.Property("bus-range")?.AsCells() ?? [0, 255];
        byte first = (byte)buses[0], last = (byte)(buses.Length > 1 ? buses[1] : 255);
        ushort segment = (ushort)(node.Property("linux,pci-domain")?.AsU32() ?? 0);
        var region = new EcamRegion(segment, first, last, registers[0].Address);
        ConfigSpace.AddRegion(region);
        var host = new PciHostBridge(region, segment, first) { FirmwareName = node.Name };
        host.AddResource(new BusRangeResource(first, last));
        AddWindows(host, node);
        DeviceTree.Add(parent, host);
        Devices++;
        PciEnumerator.Scan(host, new FdtPciBus(node));
    }

    /// <summary>
    /// The host bridge's windows, from its ranges: each a PCI address (three cells: phys.hi says
    /// the space, I/O or 32- or 64-bit memory, and whether it's prefetchable), the CPU's address
    /// for it, and the size.
    /// </summary>
    private static void AddWindows(PciHostBridge host, FdtNode node)
    {
        uint[] ranges = node.Property("ranges")?.AsCells();
        if (ranges == null)
            return;
        int childCells = node.AddressCells, parentCells = node.Parent.AddressCells, sizeCells = node.SizeCells;
        int entry = childCells + parentCells + sizeCells;
        if (childCells != 3 || ranges.Length % entry != 0)
            return;
        for (int i = 0; i < ranges.Length; i += entry)
        {
            uint high = ranges[i];
            ulong pciAddress = (ulong)ranges[i + 1] << 32 | ranges[i + 2];
            ulong cpuAddress = 0;
            for (int c = 0; c < parentCells; c++)
                cpuAddress = cpuAddress << 32 | ranges[i + childCells + c];
            ulong size = 0;
            for (int c = 0; c < sizeCells; c++)
                size = size << 32 | ranges[i + childCells + parentCells + c];
            switch (high >> 24 & 3)
            {
                case 1:
                    // I/O ports (memory-mapped at the CPU's address, where there's no port space).
                    host.AddResource(new IoPortResource((ushort)pciAddress, (ushort)(size > 0xFFFF ? 0xFFFF : size), window: true));
                    break;
                case 2:
                case 3:
                    host.AddResource(new MemoryResource(cpuAddress, size, prefetchable: (high & 1u << 30) != 0, window: true));
                    break;
            }
        }
    }

    /// <summary>Has the driver translate the interrupts that go to the controller's node.</summary>
    public static void RegisterInterruptController(FdtNode node, IFdtInterruptController controller) =>
        s_interruptControllers[node] = controller;

    /// <summary>The pin an interrupt (a node's, resolved through the interrupt tree) comes in on; throws if no driver has its controller.</summary>
    public static (IrqPin Pin, IrqConfiguration Configuration) Resolve(FdtInterrupt interrupt) =>
        s_interruptControllers.TryGetValue(interrupt.Controller, out var controller)
            ? controller.Translate(interrupt.Specifier)
            : throw new InvalidOperationException($"no driver for {interrupt.Controller.Path}, which {interrupt} goes to");

    /// <summary>Reads the device tree the bootloader passed on, if there's one. Needs the heap.</summary>
    [StartupTask, Requires<HeapReady>, Provides<DeviceTreeLoaded>]
    public static void Load()
    {
        var response = Limine.DeviceTree;
        if (response == null || response->Blob == null)
            return;
        uint size = FlattenedDeviceTree.TotalSize(new ReadOnlySpan<byte>(response->Blob, 8));
        Tree = FlattenedDeviceTree.Parse(new ReadOnlySpan<byte>(response->Blob, (int)size));
    }

    /// <summary>
    /// Logs to the console /chosen names, if it's a UART the kernel can drive (a PL011, or a
    /// memory-mapped 16550): from then on, the log goes there.
    /// </summary>
    [StartupTask, Requires<DeviceTreeLoaded>]
    public static void StartConsole()
    {
        var console = Tree?.StdoutNode;
        if (console == null)
            return;
        bool pl011 = console.IsCompatible("arm,pl011");
        bool ns16550 = console.IsCompatible("ns16550a") || console.IsCompatible("ns16550");
        var registers = console.Registers;
        if (registers.Length == 0 || !(pl011 || ns16550))
            return;
        if (pl011)
            Pl011.Start(KernelAddressSpace.MapPhysical(registers[0].Address, registers[0].Size, CacheMode.Uncached));
        else
            Ns16550Console.Start(new Ns16550Uart(Ns16550Driver.MapRegisters(registers[0].Address, console)));
    }
}
