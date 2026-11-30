namespace Csos.Acpi.Tests;

/// <summary>The tables QEMU's machines have (from make acpi-dump: q35, and the older pc), loaded and run.</summary>
public class QemuTablesTests
{
    private static (AmlInterpreter Aml, FakeHost Host) Load(string machine = "qemu-q35")
    {
        string tables = Path.Combine(AppContext.BaseDirectory, "Tables", machine);
        var host = new FakeHost();
        var aml = new AmlInterpreter(host);
        aml.Load(File.ReadAllBytes(Path.Combine(tables, "dsdt.dat")));
        foreach (string ssdt in Directory.GetFiles(tables, "ssdt*.dat").Order())
            aml.Load(File.ReadAllBytes(ssdt));
        return (aml, host);
    }

    [Theory, InlineData("qemu-q35"), InlineData("qemu-pc")]
    public void EveryDeviceEvaluates(string machine)
    {
        var (aml, host) = Load(machine);
        Assert.Empty(host.Logs);
        Assert.Equal(32, aml.IntegerBits);
        var failures = new List<string>();
        int devices = 0;
        AcpiNamespace.Walk(aml.Namespace.Root, node =>
        {
            if (node.Object is not AmlDevice)
                return;
            devices++;
            foreach (string name in new[] { "_STA", "_HID", "_CID", "_UID", "_ADR", "_SEG", "_BBN", "_CRS", "_PRS", "_PRT" })
            {
                var child = node.Child(name);
                if (child == null)
                    continue;
                try
                {
                    aml.Evaluate(child);
                }
                catch (AmlException e)
                {
                    failures.Add($"{child.Path}: {e.Message}");
                }
            }
        });
        Assert.Empty(failures);
        Assert.True(devices > 30, $"{devices} devices");
    }

    [Fact]
    public void TheKeyboardsResourcesAreItsPortsAndIrq()
    {
        var (aml, _) = Load();
        var keyboard = aml.Namespace.Find("\\_SB.PCI0.SF8.KBD");
        Assert.Equal("PNP0303", AcpiIds.Text(aml.Evaluate(keyboard.Child("_HID"))));
        var resources = Assert.IsType<AmlBuffer>(aml.Evaluate(keyboard.Child("_CRS"))).Data;
        Assert.Equal(new byte[]
        {
            0x47, 0x01, 0x60, 0x00, 0x60, 0x00, 0x01, 0x01,   // IO 0x60
            0x47, 0x01, 0x64, 0x00, 0x64, 0x00, 0x01, 0x01,   // IO 0x64
            0x22, 0x02, 0x00,                                 // IRQ 1
            0x79, 0x00,
        }, resources);
    }

    [Fact]
    public void LinkDevicesReadTheirRoutingFromTheIsaBridge()
    {
        var (aml, host) = Load();
        // PIRQA's routing register, in the ISA bridge's (00:1f.0) configuration space.
        host.PciConfig[(new PciLocation(0, 0, 0x1F, 0), 0x60)] = 0x0B;
        var link = aml.Namespace.Find("\\_SB.LNKA");
        Assert.Equal(0x0BUL, aml.EvaluateInteger(link.Child("_STA")));
        byte[] resources = Assert.IsType<AmlBuffer>(aml.Evaluate(link.Child("_CRS"))).Data;
        Assert.Equal(0x89, resources[0]);                   // an extended interrupt descriptor
        Assert.Equal(11, BitConverter.ToInt32(resources, 5));
        // _DIS sets the register's disable bit.
        aml.Evaluate(link.Child("_DIS"));
        Assert.Equal(0x8B, host.PciConfig[(new PciLocation(0, 0, 0x1F, 0), 0x60)]);
    }

    [Fact]
    public void TheRoutingTableDependsOnTheInterruptModel()
    {
        var (aml, _) = Load();
        var pci = aml.Namespace.Find("\\_SB.PCI0");
        var pic = Assert.IsType<AmlPackage>(aml.Evaluate(pci.Child("_PRT")));
        aml.Evaluate(aml.Namespace.Find("\\_PIC"), new AmlInteger(1));
        var apic = Assert.IsType<AmlPackage>(aml.Evaluate(pci.Child("_PRT")));
        Assert.Equal(pic.Elements.Length, apic.Elements.Length);
        // Each entry: address, pin, source (a link device), source index.
        var entry = Assert.IsType<AmlPackage>(apic.Elements[0]);
        Assert.Equal(4, entry.Elements.Length);
        string source = Assert.IsType<AmlReference>(entry.Elements[2]).Target.Path;
        Assert.StartsWith("\\_SB_.GSI", source);
        Assert.StartsWith("\\_SB_.LNK", Assert.IsType<AmlReference>(((AmlPackage)pic.Elements[0]).Elements[2]).Target.Path);
    }
}
