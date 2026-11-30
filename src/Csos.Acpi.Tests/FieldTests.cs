namespace Csos.Acpi.Tests;

public class FieldTests
{
    [Fact]
    public void MemoryFieldsAccessAtTheirWidth()
    {
        var m = new Machine("""
            OperationRegion (MEM0, SystemMemory, 0x1000, 0x10)
            Field (MEM0, DWordAcc, NoLock, Preserve)
            {
                DW0, 32,
                LO, 4,          // bits of the second dword: read-modify-write
                HI, 4,
                , 8,
                WD1, 16,
            }
            Method (TEST, 0) { LO = 0xA }
            """);
        for (int i = 0; i < 8; i++)
            m.Host.Memory[0x1000 + (ulong)i] = (byte)(0x10 + i);
        m.Evaluate("TEST");
        Assert.Equal(0x13121110UL, m.Integer("DW0"));
        Assert.Equal(0xAUL, m.Integer("LO"));
        Assert.Equal(0x1UL, m.Integer("HI"));     // 0x14's high nibble, kept
        Assert.Equal(0x1716UL, m.Integer("WD1"));
        Assert.Contains("write mem 0x1004 4 0x1716151a", m.Host.Accesses);
        Assert.DoesNotContain(m.Host.Accesses, a => a.EndsWith(" 1") || a.EndsWith(" 2"));
    }

    [Fact]
    public void UpdateRulesFillTheRestOfTheDatum()
    {
        var m = new Machine("""
            OperationRegion (IO0, SystemIO, 0x80, 4)
            Field (IO0, ByteAcc, NoLock, WriteAsOnes) { , 2, F1, 3 }
            Field (IO0, ByteAcc, NoLock, WriteAsZeros) { Offset (1), , 2, F2, 3 }
            Method (TEST, 0) { F1 = 0  F2 = 7 }
            """);
        m.Evaluate("TEST");
        Assert.Equal(["write io 0x80 1 0xe3", "write io 0x81 1 0x1c"], m.Host.Accesses);
    }

    [Fact]
    public void FieldsWiderThanAnIntegerAreBuffers()
    {
        var m = new Machine("""
            OperationRegion (MEM0, SystemMemory, 0x2000, 0x20)
            Field (MEM0, ByteAcc, NoLock, Preserve) { Offset (4), BIG, 72 }
            Method (TEST, 0) { BIG = Buffer () { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10 }  Return (BIG) }
            """);
        Assert.Equal(new byte[] { 1, 2, 3, 4, 5, 6, 7, 8, 9 }, m.Buffer("TEST"));
        Assert.False(m.Host.Memory.ContainsKey(0x2000 + 13));   // the tenth byte isn't the field's
    }

    [Fact]
    public void IndexFieldsGoThroughTheirIndexAndDataRegisters()
    {
        var m = new Machine("""
            OperationRegion (CMOS, SystemIO, 0x70, 2)
            Field (CMOS, ByteAcc, NoLock, Preserve) { IDX, 8, DAT, 8 }
            IndexField (IDX, DAT, ByteAcc, NoLock, Preserve) { Offset (0x10), REG0, 8, REG1, 8 }
            Method (TEST, 0) { REG1 = 0x5A  Return (REG0) }
            """);
        // The fake data port reads back what was last written to it.
        Assert.Equal(0x5AUL, m.Integer("TEST"));
        Assert.Equal(["write io 0x70 1 0x11", "write io 0x71 1 0x5a", "write io 0x70 1 0x10", "read io 0x71 1"], m.Host.Accesses);
    }

    [Fact]
    public void BankFieldsSelectTheirBankFirst()
    {
        var m = new Machine("""
            OperationRegion (IO0, SystemIO, 0x100, 8)
            Field (IO0, ByteAcc, NoLock, Preserve) { BNK, 8 }
            BankField (IO0, BNK, 3, ByteAcc, NoLock, Preserve) { Offset (4), VAL, 8 }
            Method (TEST, 0) { VAL = 0x77 }
            """);
        m.Evaluate("TEST");
        Assert.Equal(["write io 0x100 1 0x3", "write io 0x104 1 0x77"], m.Host.Accesses);
    }

    [Fact]
    public void PciConfigRegionsAreInTheirDevicesFunction()
    {
        var m = new Machine("""
            Scope (\_SB)
            {
                Device (PCI0)
                {
                    Name (_HID, EisaId ("PNP0A08"))
                    Name (_CID, EisaId ("PNP0A03"))
                    Name (_SEG, 1)
                    Name (_BBN, 0x10)
                    Device (BR0)
                    {
                        Name (_ADR, 0x00030000)
                        Device (DEV0)
                        {
                            Name (_ADR, 0x00020001)
                            OperationRegion (CFG, PCI_Config, 0, 0x100)
                            Field (CFG, DWordAcc, NoLock, Preserve) { VID, 16, DID, 16 }
                        }
                    }
                    OperationRegion (HCFG, PCI_Config, 0x40, 0x10)
                    Field (HCFG, ByteAcc, NoLock, Preserve) { HREG, 8 }
                }
            }
            """);
        // The bridge at 0001:10:03.0 (header type 1) has bus 0x20 behind it.
        var bridge = new PciLocation(1, 0x10, 3, 0);
        m.Host.PciConfig[(bridge, 0x0E)] = 1;
        m.Host.PciConfig[(bridge, 0x19)] = 0x20;
        var device = new PciLocation(1, 0x20, 2, 1);
        m.Host.PciConfig[(device, 0)] = 0x86;
        m.Host.PciConfig[(device, 1)] = 0x80;
        Assert.Equal(0x8086UL, m.Integer("\\_SB.PCI0.BR0.DEV0.VID"));
        Assert.Contains("read pci 0001:20:02.1 0x0 4", m.Host.Accesses);
        m.Integer("\\_SB.PCI0.HREG");
        Assert.Contains("read pci 0001:10:00.0 0x40 1", m.Host.Accesses);
    }

    [Fact]
    public void AccessesPastTheRegionFail()
    {
        var m = new Machine("""
            Name (LEN0, 2)      // iasl checks a constant length
            OperationRegion (MEM0, SystemMemory, 0x1000, LEN0)
            Field (MEM0, DWordAcc, NoLock, Preserve) { F0, 8 }
            """);
        var e = Assert.Throws<AmlException>(() => m.Evaluate("F0"));
        Assert.Contains("past the end", e.Message);
    }
}
