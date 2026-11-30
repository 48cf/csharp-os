namespace Csos.Fdt.Tests;

public class ParserTests
{
    [Fact]
    public void NodesAndProperties()
    {
        var tree = Dts.Parse("""
            /memreserve/ 0x40000000 0x1000;
            / {
                #address-cells = <1>;
                #size-cells = <1>;
                model = "test";
                serial@1000 {
                    compatible = "vendor,uart", "generic-uart";
                    reg = <0x1000 0x100>;
                    empty;
                    bytes = [01 02 03];
                };
                serial@2000 {
                    compatible = "vendor,uart";
                    reg = <0x2000 0x100>;
                    status = "disabled";
                };
            };
            """);

        Assert.Equal("/", tree.Root.Path);
        Assert.Equal("test", tree.Root.Property("model").AsString());
        Assert.Equal(new FdtReservation(0x40000000, 0x1000), Assert.Single(tree.Reservations));

        var serial = tree.Find("/serial@1000");
        Assert.Equal("/serial@1000", serial.Path);
        Assert.Equal("serial", serial.NodeName);
        Assert.Equal("1000", serial.UnitAddress);
        Assert.Equal(new[] { "vendor,uart", "generic-uart" }, serial.Compatible);
        Assert.True(serial.IsCompatible("generic-uart"));
        Assert.False(serial.IsCompatible("vendor"));
        Assert.True(serial.IsEnabled);
        Assert.Empty(serial.Property("empty").Value);
        Assert.Equal(new byte[] { 1, 2, 3 }, serial.Property("bytes").Value);
        Assert.Equal(new FdtRegister(0x1000, 0x100), Assert.Single(serial.Registers));

        Assert.False(tree.Find("/serial@2000").IsEnabled);
        Assert.Null(tree.Find("/serial"));   // two of them: the unit address is needed
        Assert.Null(tree.Find("/nothing"));
        Assert.Equal(3, tree.AllNodes().Count());
    }

    [Fact]
    public void AliasesAndStdoutPath()
    {
        var tree = Dts.Parse("""
            / {
                aliases { serial0 = "/soc/uart@10"; };
                chosen { stdout-path = "serial0:115200n8"; };
                soc { uart@10 { child { }; }; };
            };
            """);

        Assert.Equal("/soc/uart@10", tree.Find("serial0").Path);
        Assert.Equal("/soc/uart@10/child", tree.Find("serial0/child").Path);
        Assert.Equal("/soc/uart@10", tree.Find("/soc/uart").Path);
        Assert.Equal("/soc/uart@10", tree.StdoutNode.Path);
        Assert.Null(tree.Find("serial1"));
    }

    [Fact]
    public void PhandlesFindTheirNodes()
    {
        var tree = Dts.Parse("""
            / {
                a: first { };
                second { ref = <&a>; };
            };
            """);

        uint phandle = tree.Find("/second").Property("ref").AsU32();
        Assert.Equal("/first", tree.NodeByPhandle(phandle).Path);
        Assert.Equal(phandle, tree.Find("/first").Phandle);
        Assert.Null(tree.NodeByPhandle(phandle + 1));
    }

    [Fact]
    public void RegistersAreTranslatedThroughRanges()
    {
        var tree = Dts.Parse("""
            / {
                #address-cells = <2>;
                #size-cells = <2>;
                soc {
                    #address-cells = <1>;
                    #size-cells = <1>;
                    ranges = <0x0 0x1 0x00000000 0x10000000>;
                    bus {
                        #address-cells = <1>;
                        #size-cells = <1>;
                        ranges;
                        device@2000 { reg = <0x2000 0x100 0x3000 0x10>; };
                    };
                };
                isolated {
                    #address-cells = <1>;
                    #size-cells = <0>;
                    thing@1 { reg = <1>; };
                };
            };
            """);

        Assert.Equal(new[] { new FdtRegister(0x1_0000_2000, 0x100), new FdtRegister(0x1_0000_3000, 0x10) },
            tree.Find("/soc/bus/device@2000").Registers);
        // No ranges: its children's addresses aren't the CPU's.
        Assert.Throws<FdtException>(() => tree.Find("/isolated/thing@1").Registers);
    }

    [Fact]
    public void BadBlobsThrow()
    {
        Assert.Throws<FdtException>(() => FlattenedDeviceTree.Parse(new byte[64]));
        byte[] blob = Dts.Compile("/ { };");
        Assert.Throws<FdtException>(() => FlattenedDeviceTree.Parse(blob.AsSpan(0, blob.Length - 8)));
    }
}
