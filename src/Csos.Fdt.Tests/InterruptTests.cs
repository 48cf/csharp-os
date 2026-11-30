namespace Csos.Fdt.Tests;

public class InterruptTests
{
    private const string Controllers = """
        / {
            #address-cells = <1>;
            #size-cells = <1>;
            interrupt-parent = <&gic>;
            gic: gic {
                interrupt-controller;
                #interrupt-cells = <3>;
            };
            other: other-controller {
                interrupt-controller;
                #interrupt-cells = <1>;
            };
        """;

    [Fact]
    public void InterruptsGoToTheInheritedInterruptParent()
    {
        var tree = Dts.Parse(Controllers + """
                soc {
                    uart@100 { reg = <0x100 0x10>; interrupts = <0 1 4>, <0 2 4>; };
                    timer { interrupt-parent = <&other>; interrupts = <7>; };
                };
            };
            """);

        var uart = FdtInterrupts.Of(tree.Find("/soc/uart@100"));
        Assert.Equal(2, uart.Length);
        Assert.All(uart, i => Assert.Equal("/gic", i.Controller.Path));
        Assert.Equal(new uint[] { 0, 2, 4 }, uart[1].Specifier);

        var timer = Assert.Single(FdtInterrupts.Of(tree.Find("/soc/timer")));
        Assert.Equal("/other-controller", timer.Controller.Path);
        Assert.Equal(new uint[] { 7 }, timer.Specifier);

        Assert.Empty(FdtInterrupts.Of(tree.Find("/soc")));
    }

    [Fact]
    public void InterruptsExtendedNamesAParentForEach()
    {
        var tree = Dts.Parse(Controllers + """
                device { interrupts-extended = <&gic 1 2 3>, <&other 9>; };
            };
            """);

        var interrupts = FdtInterrupts.Of(tree.Find("/device"));
        Assert.Equal(new[] { "/gic <1 2 3>", "/other-controller <9>" }, interrupts.Select(i => i.ToString()));
    }

    [Fact]
    public void ANexusMapsItsChildrensInterrupts()
    {
        // A PCI host bridge's map, the way QEMU's virt machine has it: device d's pin p goes to
        // SPI 3 + (d + p - 1) mod 4.
        var tree = Dts.Parse(Controllers + """
                pci {
                    #address-cells = <3>;
                    #size-cells = <2>;
                    #interrupt-cells = <1>;
                    interrupt-map-mask = <0x1800 0 0 7>;
                    interrupt-map = <0x0000 0 0 1 &gic 0 3 4>, <0x0000 0 0 2 &gic 0 4 4>,
                                    <0x0800 0 0 1 &gic 0 4 4>, <0x0800 0 0 2 &gic 0 5 4>;
                };
            };
            """);
        var pci = tree.Find("/pci");

        // Device 1, function 2 (the mask drops the function), pin INTB.
        var interrupt = FdtInterrupts.Map(pci, [1 << 11 | 2 << 8, 0, 0], [2]);
        Assert.Equal("/gic <0 5 4>", interrupt.ToString());
        Assert.Equal("/gic <0 3 4>", FdtInterrupts.Map(pci, [0, 0, 0], [1]).ToString());
        Assert.Throws<FdtException>(() => FdtInterrupts.Map(pci, [0, 0, 0], [3]));
    }

    [Fact]
    public void QemuVirtsDevicesInterruptTheGic()
    {
        var tree = Trees.Load("qemu-virt");
        var gic = tree.Root.Children.Single(n => n.IsCompatible("arm,gic-v3"));

        var uart = tree.StdoutNode;
        Assert.True(uart.IsCompatible("arm,pl011"));
        Assert.Equal(new FdtRegister(0x0900_0000, 0x1000), Assert.Single(uart.Registers));
        var uartInterrupt = Assert.Single(FdtInterrupts.Of(uart));
        Assert.Same(gic, uartInterrupt.Controller);
        Assert.Equal(new uint[] { 0, 1, 4 }, uartInterrupt.Specifier);   // SPI 1, level high

        // The timer's four are PPIs.
        var timer = tree.Root.Children.Single(n => n.IsCompatible("arm,armv8-timer"));
        Assert.All(FdtInterrupts.Of(timer), i => Assert.Equal(1u, i.Specifier[0]));

        var mmio = tree.AllNodes().Where(n => n.IsCompatible("virtio,mmio")).ToList();
        Assert.Equal(32, mmio.Count);
        Assert.All(mmio, n => Assert.Same(gic, Assert.Single(FdtInterrupts.Of(n)).Controller));

        // INTx through the host bridge's map: device 1's INTA is SPI 4.
        var pci = tree.Root.Children.Single(n => n.IsCompatible("pci-host-ecam-generic"));
        Assert.Equal(new uint[] { 0, 4, 4 }, FdtInterrupts.Map(pci, [1 << 11, 0, 0], [1]).Specifier);
    }

    [Fact]
    public void QemuVirtsPciHostBridge()
    {
        var tree = Trees.Load("qemu-virt");
        var pci = tree.Root.Children.Single(n => n.IsCompatible("pci-host-ecam-generic"));
        // ECAM, 256 buses' worth, above 4 GiB (highmem-ecam).
        Assert.Equal(new FdtRegister(0x40_1000_0000, 0x1000_0000), Assert.Single(pci.Registers));
        // A 32-bit memory address on the bus is the same address to the CPU.
        Assert.Equal(0x1000_2000ul, pci.TranslateToCpu([0x0200_0000, 0, 0x1000_2000], pci));
        // I/O port 0x10 is at 0x3eff0010.
        Assert.Equal(0x3eff_0010ul, pci.TranslateToCpu([0x0100_0000, 0, 0x10], pci));
    }
}
