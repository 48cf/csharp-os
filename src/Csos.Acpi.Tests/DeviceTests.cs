namespace Csos.Acpi.Tests;

public class ResourceTests
{
    private static List<AcpiResource> Parse(string template)
    {
        var m = new Machine($"Name (RT00, ResourceTemplate () {{ {template} }})");
        return AcpiResources.Parse(m.Buffer("RT00"));
    }

    [Fact]
    public void SmallDescriptors()
    {
        var r = Parse("""
            IO (Decode16, 0x60, 0x60, 1, 1)
            FixedIO (0x3F8, 8)
            IRQNoFlags () { 1, 12 }
            IRQ (Level, ActiveLow, Shared) { 9 }
            DMA (Compatibility, NotBusMaster, Transfer8) { 2 }
            """);
        Assert.Equal(5, r.Count);
        var io = Assert.IsType<AcpiIoPorts>(r[0]);
        Assert.Equal((0x60, 0x60, 1), (io.Minimum, io.Maximum, io.Length));
        Assert.True(io.Decodes16Bits);
        var fixedIo = Assert.IsType<AcpiIoPorts>(r[1]);
        Assert.Equal((0x3F8, 8, false), (fixedIo.Minimum, fixedIo.Length, fixedIo.Decodes16Bits));
        var irq = Assert.IsType<AcpiInterrupt>(r[2]);
        Assert.Equal(new uint[] { 1, 12 }, irq.Interrupts);
        Assert.False(irq.Extended || irq.LevelTriggered || irq.ActiveLow || irq.Shared);
        var level = Assert.IsType<AcpiInterrupt>(r[3]);
        Assert.Equal(new uint[] { 9 }, level.Interrupts);
        Assert.True(level.LevelTriggered && level.ActiveLow && level.Shared);
        Assert.Equal(1 << 2, Assert.IsType<AcpiDma>(r[4]).Channels);
    }

    [Fact]
    public void LargeDescriptors()
    {
        var r = Parse("""
            Memory32Fixed (ReadWrite, 0xFED00000, 0x400)
            Memory32 (ReadOnly, 0x1000, 0x2000, 0x10, 0x100)
            Interrupt (ResourceConsumer, Level, ActiveHigh, Shared) { 16, 17 }
            WordBusNumber (ResourceProducer, MinFixed, MaxFixed, PosDecode, 0, 0, 0xFF, 0, 0x100)
            WordIO (ResourceProducer, MinFixed, MaxFixed, PosDecode, EntireRange, 0, 0xD00, 0xFFFF, 0, 0xF300)
            DWordMemory (ResourceProducer, PosDecode, MinFixed, MaxFixed, Prefetchable, ReadWrite,
                0, 0xC0000000, 0xFEBFFFFF, 0, 0x3EC00000)
            QWordMemory (ResourceProducer, PosDecode, MinFixed, MaxFixed, Cacheable, ReadWrite,
                0, 0x800000000, 0x8FFFFFFFF, 0x1000, 0x100000000)
            ExtendedMemory (ResourceConsumer, PosDecode, MinFixed, MaxFixed, NonCacheable, ReadWrite,
                0, 0x10000, 0x1FFFF, 0, 0x10000, 0)
            """);
        Assert.Equal(8, r.Count);
        var fixedMemory = Assert.IsType<AcpiMemory>(r[0]);
        Assert.Equal((0xFED00000UL, 0xFED003FFUL, 0x400UL, true), (fixedMemory.Minimum, fixedMemory.Maximum, fixedMemory.Length, fixedMemory.Writable));
        var memory = Assert.IsType<AcpiMemory>(r[1]);
        Assert.Equal((0x1000UL, 0x2000UL, 0x100UL, false), (memory.Minimum, memory.Maximum, memory.Length, memory.Writable));
        var gsi = Assert.IsType<AcpiInterrupt>(r[2]);
        Assert.Equal(new uint[] { 16, 17 }, gsi.Interrupts);
        Assert.True(gsi.Extended && gsi.LevelTriggered && !gsi.ActiveLow && gsi.Shared && gsi.Consumer);
        var buses = Assert.IsType<AcpiAddressSpace>(r[3]);
        Assert.Equal((AcpiAddressSpaceType.BusNumber, true, 0UL, 0xFFUL, 0x100UL), (buses.Type, buses.Producer, buses.Minimum, buses.Maximum, buses.Length));
        var io = Assert.IsType<AcpiAddressSpace>(r[4]);
        Assert.Equal((AcpiAddressSpaceType.Io, 0xD00UL, 0xF300UL), (io.Type, io.Minimum, io.Length));
        var window = Assert.IsType<AcpiAddressSpace>(r[5]);
        Assert.Equal((0xC0000000UL, 0xFEBFFFFFUL, true), (window.Minimum, window.Maximum, window.Prefetchable));
        var high = Assert.IsType<AcpiAddressSpace>(r[6]);
        Assert.Equal((0x800000000UL, 0x100000000UL, 0x1000UL, false), (high.Minimum, high.Length, high.Translation, high.Prefetchable));
        var extended = Assert.IsType<AcpiAddressSpace>(r[7]);
        Assert.Equal((false, 0x10000UL, 0x10000UL), (extended.Producer, extended.Minimum, extended.Length));
    }

    [Fact]
    public void QemusHostBridgeWindows()
    {
        var host = new FakeHost();
        var aml = new AmlInterpreter(host);
        aml.Load(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Tables", "qemu-q35", "dsdt.dat")));
        var pci = aml.Namespace.Find("\\_SB.PCI0");
        var resources = aml.CurrentResources(pci);
        var buses = resources.OfType<AcpiAddressSpace>().Single(r => r.Type == AcpiAddressSpaceType.BusNumber);
        Assert.Equal((0UL, 0xFFUL), (buses.Minimum, buses.Maximum));
        Assert.Contains(resources.OfType<AcpiAddressSpace>(), r => r.Type == AcpiAddressSpaceType.Io && r.Producer);
        Assert.Contains(resources.OfType<AcpiAddressSpace>(), r => r.Type == AcpiAddressSpaceType.Memory && r.Producer);
    }
}

public class DeviceInitializationTests
{
    [Fact]
    public void IdsAndStatus()
    {
        var m = new Machine("""
            Scope (\_SB)
            {
                Device (DEV0) { Name (_HID, "ACPI0003") Name (_CID, Package () { EisaId ("PNP0C0A"), "CSOS0001" }) }
                Device (DEV1) { Name (_HID, EisaId ("PNP0501")) Name (_CID, EisaId ("PNP0500")) Method (_STA, 0) { Return (0x0B) } }
            }
            """);
        var dev0 = m.Aml.Namespace.Find("\\_SB.DEV0");
        var dev1 = m.Aml.Namespace.Find("\\_SB.DEV1");
        Assert.Equal("ACPI0003", m.Aml.HardwareId(dev0));
        Assert.Equal(new[] { "PNP0C0A", "CSOS0001" }, m.Aml.CompatibleIds(dev0));
        Assert.True(m.Aml.HasId(dev1, "PNP0500"));
        Assert.False(m.Aml.HasId(dev1, "PNP0C0A"));
        Assert.Equal(DeviceStatus.Default, m.Aml.Status(dev0));
        Assert.Equal(DeviceStatus.Present | DeviceStatus.Enabled | DeviceStatus.Functioning, m.Aml.Status(dev1));
    }

    [Fact]
    public void InitializationRunsRegThenIniInOrder()
    {
        var m = new Machine("""
            Name (LOG0, "")
            Method (LOG, 1) { LOG0 = Concatenate (Concatenate (LOG0, Arg0), " ") }
            Scope (\_SB)
            {
                Method (_INI, 0) { LOG ("sb") }
                Device (PCI0)
                {
                    Name (_HID, EisaId ("PNP0A08"))
                    OperationRegion (CFG, PCI_Config, 0, 0x100)
                    Method (_REG, 2) { If (Arg0 == 2 && Arg1 == 1) { LOG ("reg-pci") } }
                    Method (_INI, 0) { LOG ("pci0") }
                    Device (CHLD) { Name (_ADR, 0) Method (_INI, 0) { LOG ("child") } }
                }
                Device (GONE)   // not there: neither it nor what's below is initialized
                {
                    Name (_HID, "CSOS0001")
                    Name (_STA, 0)
                    Method (_INI, 0) { LOG ("gone") }
                    Device (BLOW) { Name (_ADR, 0) Method (_INI, 0) { LOG ("below-gone") } }
                }
                Device (DOCK)   // not there, but functioning: what's below it is
                {
                    Name (_HID, "CSOS0002")
                    Name (_STA, 0x08)
                    Method (_INI, 0) { LOG ("dock") }
                    Device (BLOW) { Name (_ADR, 0) Method (_INI, 0) { LOG ("below-dock") } }
                }
                Device (FAIL) { Name (_HID, "CSOS0003") Name (ZRO0, 0) Method (_INI, 0) { LOG (1 / ZRO0) } }
                Device (LAST) { Name (_HID, "CSOS0004") Method (_INI, 0) { LOG ("last") } }
            }
            """);
        m.Aml.InitializeDevices();
        Assert.Equal("reg-pci sb pci0 child below-dock last ", m.String("LOG0"));
        Assert.Contains(m.Host.Logs, l => l.Contains("\\_SB_.FAIL._INI"));
    }
}

public class PciRoutingTests
{
    private static (AmlInterpreter Aml, FakeHost Host) LoadQ35()
    {
        var host = new FakeHost();
        var aml = new AmlInterpreter(host);
        aml.Load(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Tables", "qemu-q35", "dsdt.dat")));
        return (aml, host);
    }

    private static readonly PciLocation IsaBridge = new(0, 0, 0x1F, 0);

    [Fact]
    public void ApicModeRoutesToGsiLinks()
    {
        var (aml, _) = LoadQ35();
        aml.Evaluate(aml.Namespace.Find("\\_PIC"), new AmlInteger(1));
        var table = aml.RoutingTable(aml.Namespace.Find("\\_SB.PCI0"));
        Assert.NotNull(table);
        // Device 2's INTA#.
        var entry = table.Single(e => e.Device == 2 && e.Pin == 0);
        Assert.StartsWith("\\_SB_.GSI", entry.Link.Path);
        var route = aml.RouteInterrupt(entry);
        Assert.InRange(route.Interrupt, 16u, 23u);
        Assert.True(route.LevelTriggered && route.Shared);
    }

    [Fact]
    public void PicModeRoutesThroughTheIsaBridgesPirqRegisters()
    {
        var (aml, host) = LoadQ35();
        var table = aml.RoutingTable(aml.Namespace.Find("\\_SB.PCI0"));
        var entry = table.First(e => e.Link.Path == "\\_SB_.LNKA");
        // The firmware routed PIRQA to IRQ 11.
        host.PciConfig[(IsaBridge, 0x60)] = 0x0B;
        var route = aml.RouteInterrupt(entry);
        Assert.Equal(11u, route.Interrupt);
        Assert.True(route.LevelTriggered);
    }

    [Fact]
    public void ADisabledLinkIsRoutedFromItsPossibleSettings()
    {
        var (aml, host) = LoadQ35();
        var table = aml.RoutingTable(aml.Namespace.Find("\\_SB.PCI0"));
        var entry = table.First(e => e.Link.Path == "\\_SB_.LNKB");
        // PIRQB disabled (bit 7): _SRS routes it to the first IRQ its _PRS offers (5).
        host.PciConfig[(IsaBridge, 0x61)] = 0x80;
        var route = aml.RouteInterrupt(entry);
        Assert.Equal(5u, route.Interrupt);
        Assert.Equal(5, host.PciConfig[(IsaBridge, 0x61)]);
    }

    [Fact]
    public void EncodedInterruptsParseBack()
    {
        var gsi = new AcpiInterrupt([20], extended: true, levelTriggered: true, activeLow: true, shared: true, consumer: true);
        var parsed = Assert.IsType<AcpiInterrupt>(AcpiResources.Parse(AcpiResources.Encode(gsi)).Single());
        Assert.Equal(new uint[] { 20 }, parsed.Interrupts);
        Assert.Equal((true, true, true, true, true), (parsed.Extended, parsed.LevelTriggered, parsed.ActiveLow, parsed.Shared, parsed.Consumer));
        var irq = new AcpiInterrupt([10], extended: false, levelTriggered: true, activeLow: true, shared: true, consumer: true);
        var parsedIrq = Assert.IsType<AcpiInterrupt>(AcpiResources.Parse(AcpiResources.Encode(irq)).Single());
        Assert.Equal(new uint[] { 10 }, parsedIrq.Interrupts);
        Assert.Equal((false, true, true, true), (parsedIrq.Extended, parsedIrq.LevelTriggered, parsedIrq.ActiveLow, parsedIrq.Shared));
    }
}
