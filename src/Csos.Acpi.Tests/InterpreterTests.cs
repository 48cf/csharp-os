namespace Csos.Acpi.Tests;

public class InterpreterTests
{
    private static AmlInteger I(ulong value) => new(value);

    [Fact]
    public void NamesHoldData()
    {
        var m = new Machine("""
            Name (INT0, 0x12345678)
            Name (STR0, "hello")
            Name (BUF0, Buffer (4) { 1, 2 })
            Name (PKG0, Package () { 1, "two", Package () { 3 }, INT0 })
            Scope (\_SB) { Device (DEV0) { Name (_HID, EisaId ("PNP0A03")) } }
            """);
        Assert.Equal(0x12345678UL, m.Integer("INT0"));
        Assert.Equal("hello", m.String("\\STR0"));
        Assert.Equal(new byte[] { 1, 2, 0, 0 }, m.Buffer("BUF0"));
        var package = Assert.IsType<AmlPackage>(m.Evaluate("PKG0"));
        Assert.Equal(4, package.Elements.Length);
        Assert.Equal("two", Assert.IsType<AmlString>(package.Elements[1]).Value);
        // A name in a package is a reference to the object.
        Assert.Same(m.Aml.Namespace.Find("INT0"), Assert.IsType<AmlReference>(package.Elements[3]).Target);
        Assert.Equal("PNP0A03", AcpiIds.Text(m.Evaluate("\\_SB.DEV0._HID")));
        Assert.Equal("\\_SB_.DEV0._HID", m.Aml.Namespace.Find("_SB.DEV0._HID").Path);
    }

    [Fact]
    public void MethodsTakeArgumentsAndReturnValues()
    {
        var m = new Machine("""
            Method (ADD3, 3) { Return (Arg0 + Arg1 + Arg2) }
            Method (CALC, 2)
            {
                Local0 = ADD3 (Arg0, Arg1, 1)
                Divide (Local0 * 2, 7, Local2, Local3)
                Return (Local2 * 100 + Local3)
            }
            Method (FACT, 1) { If (Arg0 <= 1) { Return (1) } Return (Arg0 * FACT (Arg0 - 1)) }
            Method (NONE, 0) { }
            """);
        Assert.Equal(6UL, m.Integer("ADD3", I(1), I(2), I(3)));
        Assert.Equal(6UL * 100 + 8, m.Integer("CALC", I(10), I(20)));
        Assert.Equal(3628800UL, m.Integer("FACT", I(10)));
        Assert.Null(m.Evaluate("NONE"));
    }

    [Fact]
    public void IntegerArithmetic()
    {
        ulong[] results = Machine.IntegerExpressions("""
            Name (VAL0, 10)
            """,
            "VAL0 % 4", "~0 & 0xFF", "1 << 4", "0x80 >> 3", "1 << 64", "0 - 1", "NAnd (0xF0, 0x30)", "NOr (1, 2)",
            "0xF0 ^ 0xFF", "FindSetLeftBit (0x50)", "FindSetRightBit (0x50)", "FindSetLeftBit (0)",
            "ToBCD (1234)", "FromBCD (0x5678)", "LAnd (1, 2)", "LOr (0, 0)", "!5", "VAL0++", "VAL0--");
        Assert.Equal(new ulong[] { 2, 0xFF, 16, 16, 0, ulong.MaxValue, ~0x30UL, ~3UL, 0x0F, 7, 5, 0, 0x1234, 5678, ulong.MaxValue, 0, 0, 11, 10 }, results);
    }

    [Fact]
    public void ControlFlow()
    {
        var m = new Machine("""
            Method (LOOP, 0)
            {
                Local0 = 0
                Local1 = 0
                While (Local0 < 10)
                {
                    Local0++
                    If (Local0 == 3) { Continue }
                    If (Local0 == 8) { Break }
                    Local1 += Local0
                }
                Return (Local1)
            }
            // An If at the end of an If's body: the Else after them is the outer one's.
            Method (ELS1, 2)
            {
                If (Arg0)
                {
                    If (Arg1) { Return (1) }
                }
                Else
                {
                    Return (2)
                }
                Return (3)
            }
            Method (RETW, 0) { While (One) { If (One) { Return (42) } } }
            """);
        Assert.Equal(1UL + 2 + 4 + 5 + 6 + 7, m.Integer("LOOP"));
        Assert.Equal(1UL, m.Integer("ELS1", I(1), I(1)));
        Assert.Equal(3UL, m.Integer("ELS1", I(1), I(0)));
        Assert.Equal(2UL, m.Integer("ELS1", I(0), I(1)));
        Assert.Equal(42UL, m.Integer("RETW"));
    }

    [Fact]
    public void StoresConvertToTheTargetsType()
    {
        var r = Machine.Expressions("""
            Name (INT0, 0)
            Name (STR0, "")
            Name (BUF0, Buffer (4) { })
            Name (BUF1, Buffer (4) { 0xFF, 0xFF, 0xFF, 0xFF })
            Method (TEST, 0)
            {
                INT0 = "1A2B"                            // a string is hexadecimal
                STR0 = 0x1F                              // an integer becomes hexadecimal digits
                BUF0 = Buffer () { 9, 8, 7, 6, 5, 4 }    // truncated to the buffer's length
                BUF1 = Buffer () { 1 }                   // padded with zeros
            }
            """,
            "INT0", "STR0", "BUF0", "BUF1", "ToInteger (\"123\")", "ToInteger (\"0x123\")", "ToInteger (Buffer () { 1, 2 })");
        Assert.Equal(0x1A2BUL, ((AmlInteger)r[0]).Value);
        Assert.Equal("000000000000001F", ((AmlString)r[1]).Value);
        Assert.Equal(new byte[] { 9, 8, 7, 6 }, ((AmlBuffer)r[2]).Data);
        Assert.Equal(new byte[] { 1, 0, 0, 0 }, ((AmlBuffer)r[3]).Data);
        Assert.Equal(123UL, ((AmlInteger)r[4]).Value);
        Assert.Equal(0x123UL, ((AmlInteger)r[5]).Value);
        Assert.Equal(0x0201UL, ((AmlInteger)r[6]).Value);
    }

    [Fact]
    public void StringsAndBuffers()
    {
        var r = Machine.Expressions("Name (STR0, \"hello\")",
            "Concatenate (\"abc\", \"def\")",
            "Concatenate (Buffer () { 1 }, Buffer () { 2, 3 })",
            "Concatenate (0x0102, 0x03)",
            "ToHexString (0xBEEF)",
            "ToDecimalString (1234)",
            "ToString (Buffer () { 0x41, 0x42, 0, 0x43 }, Ones)",
            "Mid (\"abcdef\", 2, 3)",
            "SizeOf (STR0)",
            "ToBuffer (\"AB\")",
            "\"abc\" == \"abc\"",
            "\"abc\" < \"abd\"",
            "Buffer () { 1, 2 } == Buffer () { 1, 2 }",
            "Buffer () { 1, 2 } > Buffer () { 1 }",
            "ConcatenateResTemplate (ResourceTemplate () { IRQNoFlags () { 1 } }, ResourceTemplate () { IRQNoFlags () { 12 } })");
        Assert.Equal("abcdef", ((AmlString)r[0]).Value);
        Assert.Equal(new byte[] { 1, 2, 3 }, ((AmlBuffer)r[1]).Data);
        Assert.Equal(new byte[] { 2, 1, 0, 0, 0, 0, 0, 0, 3, 0, 0, 0, 0, 0, 0, 0 }, ((AmlBuffer)r[2]).Data);
        Assert.Equal("0xBEEF", ((AmlString)r[3]).Value);
        Assert.Equal("1234", ((AmlString)r[4]).Value);
        Assert.Equal("AB", ((AmlString)r[5]).Value);
        Assert.Equal("cde", ((AmlString)r[6]).Value);
        Assert.Equal(5UL, ((AmlInteger)r[7]).Value);
        Assert.Equal(new byte[] { 0x41, 0x42, 0 }, ((AmlBuffer)r[8]).Data);
        for (int i = 9; i <= 12; i++)
            Assert.Equal(ulong.MaxValue, ((AmlInteger)r[i]).Value);
        Assert.Equal(new byte[] { 0x22, 0x02, 0x00, 0x22, 0x00, 0x10, 0x79, 0x00 }, ((AmlBuffer)r[13]).Data);
    }

    [Fact]
    public void PackagesAndReferences()
    {
        ulong[] results = Machine.IntegerExpressions("""
            Name (PKG0, Package (4) { 10, 20, 30 })
            Name (BUF0, Buffer () { 1, 2, 3 })
            Name (VAL0, 5)
            Name (VAL1, 0)
            Name (VAL2, 0)
            Method (SET, 2) { Arg0 = Arg1 }           // Arg0 holds a reference: stores through it
            Method (TEST, 0, Serialized)
            {
                PKG0 [1] = 21
                Index (BUF0, 2) = 0x33
                Local0 = RefOf (VAL0)
                SET (Local0, 6)
                SET (RefOf (Local1), 7)
                VAL1 = Local1
                VAL2 = DerefOf (PKG0 [2]) + DerefOf (Index (BUF0, 0))
            }
            """,
            "DerefOf (PKG0 [1])", "DerefOf (BUF0 [2])", "VAL0", "VAL1", "VAL2", "SizeOf (PKG0)",
            "ObjectType (PKG0 [3])", "ObjectType (VAL0)", "ObjectType (TEST)", "ObjectType (\\_SB)",
            "Match (PKG0, MEQ, 30, MTR, 0, 0)", "Match (PKG0, MGT, 100, MTR, 0, 0)", "Match (PKG0, MGE, 15, MLT, 25, 0)",
            "CondRefOf (\\_SB.NONE)", "CondRefOf (VAL0)");
        Assert.Equal(new ulong[] { 21, 0x33, 6, 7, 31, 4, 0, 1, 8, 6, 2, ulong.MaxValue, 1, 0, ulong.MaxValue }, results);
    }

    [Fact]
    public void VarPackagesAndCondRefOfTargets()
    {
        var m = new Machine("""
            Name (VAL0, 9)
            Method (VARP, 1) { Local0 = Package (Arg0) { 1 }  Return (SizeOf (Local0)) }
            Method (COND, 0)
            {
                If (CondRefOf (VAL0, Local0)) { Return (DerefOf (Local0)) }
                Return (0)
            }
            """);
        Assert.Equal(9UL, m.Integer("VARP", I(9)));
        Assert.Equal(9UL, m.Integer("COND"));
    }

    [Fact]
    public void BufferFieldsWriteTheirBuffer()
    {
        var m = new Machine("""
            Name (BUF0, Buffer (16) { })
            CreateDWordField (BUF0, 0, DW0)
            CreateWordField (BUF0, 4, WD0)
            CreateBitField (BUF0, 48, BIT0)
            CreateField (BUF0, 52, 4, NIB0)
            CreateField (BUF0, 64, 64, QW0)
            CreateField (BUF0, 0, 128, ALL0)
            Method (TEST, 0)
            {
                DW0 = 0x11223344
                WD0 = 0xAABBCC          // truncated to 16 bits
                BIT0 = 1
                NIB0 = 0xF
                QW0 = 0x0102030405060708
            }
            Method (RESB, 0)
            {
                Local0 = ResourceTemplate () { IO (Decode16, 0x3F8, 0x3F8, 1, 8) }
                CreateWordField (Local0, 2, MIN)
                MIN = 0x2F8
                Return (Local0)
            }
            """);
        m.Evaluate("TEST");
        Assert.Equal(new byte[] { 0x44, 0x33, 0x22, 0x11, 0xCC, 0xBB, 0xF1, 0, 8, 7, 6, 5, 4, 3, 2, 1 }, m.Buffer("BUF0"));
        Assert.Equal(0x11223344UL, m.Integer("DW0"));
        Assert.Equal(16, m.Buffer("ALL0").Length);
        // A field made in a method goes when it returns; the buffer it was in keeps what was written.
        Assert.Equal(new byte[] { 0x47, 0x01, 0xF8, 0x02, 0xF8, 0x03, 0x01, 0x08, 0x79, 0x00 }, m.Buffer("RESB"));
        Assert.Null(m.Aml.Namespace.Find("RESB.MIN_"));
    }

    [Fact]
    public void ObjectsAMethodMakesGoWhenItReturns()
    {
        var m = new Machine("""
            Method (MAKE, 1, Serialized)
            {
                Name (TEMP, 0)
                TEMP += Arg0
                Return (INNR (TEMP))
            }
            Method (INNR, 1, Serialized) { Name (TEMP, 100) Return (TEMP + Arg0) }   // its own TEMP
            """);
        // Each call makes TEMP afresh (if the first call's were still there, the second would fail).
        Assert.Equal(105UL, m.Integer("MAKE", I(5)));
        Assert.Equal(107UL, m.Integer("MAKE", I(7)));
        Assert.Null(m.Aml.Namespace.Find("MAKE.TEMP"));
        Assert.Null(m.Aml.Namespace.Find("INNR.TEMP"));
    }

    [Fact]
    public void ScopesAliasesAndLaterTables()
    {
        var m = new Machine("""
            Scope (\_SB)
            {
                Name (ROOT, 7)
                Device (PCI0)
                {
                    Name (_HID, EisaId ("PNP0A08"))
                    Method (GET, 0) { Return (^^ROOT) }    // up two: from the method to PCI0, to \_SB
                }
            }
            Alias (\_SB.PCI0, \PCIA)
            """);
        Assert.Equal(7UL, m.Integer("\\_SB.PCI0.GET"));
        Assert.Same(m.Aml.Namespace.Find("\\_SB.PCI0"), m.Aml.Namespace.Find("\\PCIA"));
        Assert.Equal("PNP0A08", AcpiIds.Text(m.Evaluate("\\PCIA._HID")));

        // An SSDT adds to what the DSDT made.
        m.Aml.Load(Asl.Compile("""
            External (\_SB.PCI0, DeviceObj)
            Scope (\_SB.PCI0) { Device (ISA) { Name (_ADR, 0x001F0000) } }
            """, signature: "SSDT"));
        Assert.Equal(0x001F0000UL, m.Integer("\\_SB.PCI0.ISA._ADR"));
    }

    [Fact]
    public void SearchRulesFindSingleNamesInParentScopes()
    {
        var m = new Machine("""
            Name (OUTR, 1)
            Scope (\_SB) { Device (DEV0) { Name (_ADR, 0) Method (GET, 0) { Return (OUTR) } Name (INNR, 2) } }
            Method (\_SB.DEV0.GET2, 0) { Return (INNR) }
            """);
        Assert.Equal(1UL, m.Integer("\\_SB.DEV0.GET"));
        Assert.Equal(2UL, m.Integer("\\_SB.DEV0.GET2"));
        // A predefined child is looked up only in the device itself.
        Assert.Null(m.Aml.Namespace.Find("\\_SB.DEV0").Child("OUTR"));
    }

    [Fact]
    public void OsiAndTheDebugObject()
    {
        var m = new Machine("""
            Method (TEST, 0) { Debug = "checking" }
            """);
        m.Evaluate("TEST");
        Assert.Contains(m.Host.Logs, l => l.Contains("\"checking\""));
        var r = Machine.Expressions("", "_OSI (\"Windows 2015\")", "_OSI (\"Linux\")", "_REV", "\\_OS");
        Assert.Equal(ulong.MaxValue, ((AmlInteger)r[0]).Value);
        Assert.Equal(0UL, ((AmlInteger)r[1]).Value);
        Assert.Equal(2UL, ((AmlInteger)r[2]).Value);
        Assert.Equal("Microsoft Windows NT", ((AmlString)r[3]).Value);
    }

    [Fact]
    public void Revision1TablesHave32BitIntegers()
    {
        var m = new Machine("""
            Method (ALL1, 0) { Return (Ones) }
            Method (WRAP, 0) { Return (0xFFFFFFFF + 1) }
            Method (BUFI, 0) { Return (Buffer () { 1, 2, 3, 4, 5 } + 0) }
            """, revision: 1);
        Assert.Equal(32, m.Aml.IntegerBits);
        Assert.Equal(0xFFFFFFFFUL, m.Integer("ALL1"));
        Assert.Equal(0UL, m.Integer("WRAP"));
        Assert.Equal(0x04030201UL, m.Integer("BUFI"));
    }

    [Fact]
    public void NotifySleepAndMutexes()
    {
        var m = new Machine("""
            Mutex (MTX0, 0)
            Event (EVT0)
            Scope (\_SB) { Device (DEV0) { Name (_ADR, 0) } }
            Name (RES0, 0)
            Name (RES1, 0)
            Method (TEST, 0)
            {
                Acquire (MTX0, 0xFFFF)
                Notify (\_SB.DEV0, 0x80)
                Sleep (5)
                Stall (10)
                Release (MTX0)
                Signal (EVT0)
                RES0 = Wait (EVT0, 0)        // signaled: 0
                RES1 = Wait (EVT0, 0)        // not: timed out
                Return (Timer)
            }
            """);
        Assert.Equal(50_000UL + 100, m.Integer("TEST"));
        Assert.Equal(0UL, m.Integer("RES0"));
        Assert.NotEqual(0UL, m.Integer("RES1"));
        Assert.Equal([("\\_SB_.DEV0", 0x80UL)], m.Host.Notifications);
    }

    [Fact]
    public void LoadingSkipsWhatFailsAndKeepsTheRest()
    {
        var m = new Machine("""
            External (UNDF, IntObj)
            Scope (\_SB)
            {
                Device (BAD0)
                {
                    Name (_HID, "CSOS0001")
                    If (UNDF) { Name (NEVR, 1) }    // UNDF doesn't exist: the If is skipped
                    Name (AFTR, 2)
                }
                Device (GOOD) { Name (_HID, "CSOS0002") }
            }
            """);
        Assert.Equal(2UL, m.Integer("\\_SB.BAD0.AFTR"));
        Assert.Null(m.Aml.Namespace.Find("\\_SB.BAD0.NEVR"));
        Assert.Equal("CSOS0002", m.String("\\_SB.GOOD._HID"));
        Assert.Contains(m.Host.Logs, l => l.Contains("UNDF"));
    }

    [Fact]
    public void ErrorsInMethodsSayWhere()
    {
        var m = new Machine("""
            Method (INNR, 1) { Return (10 / Arg0) }
            Method (OUTR, 0) { Return (INNR (0)) }
            """);
        var e = Assert.Throws<AmlException>(() => m.Evaluate("OUTR"));
        Assert.Contains("\\OUTR", e.Message);
        Assert.Contains("\\INNR", e.Message);
        Assert.Contains("Divide by zero", e.Message);
    }
}

public class FirmwarePatternTests
{
    [Fact]
    public void SwitchAndCase()
    {
        // iasl compiles Switch into a While with a temporary name (_T_0) holding the value.
        var m = new Machine("""
            Method (SWCH, 1, Serialized)
            {
                Switch (ToInteger (Arg0))
                {
                    Case (1) { Return ("one") }
                    Case (Package () { 2, 3 }) { Return ("two or three") }
                    Default { Return ("other") }
                }
                Return ("unreachable")
            }
            Method (SWST, 1, Serialized)
            {
                Switch (Arg0)
                {
                    Case ("a") { Return (1) }
                    Case ("b") { Return (2) }
                }
                Return (0)
            }
            """);
        Assert.Equal("one", m.String("SWCH", new AmlInteger(1)));
        Assert.Equal("two or three", m.String("SWCH", new AmlInteger(3)));
        Assert.Equal("other", m.String("SWCH", new AmlInteger(9)));
        Assert.Equal(2UL, m.Integer("SWST", new AmlString("b")));
        Assert.Equal(0UL, m.Integer("SWST", new AmlString("z")));
        Assert.Null(m.Aml.Namespace.Find("SWCH._T_0"));
    }

    [Fact]
    public void DeviceSpecificMethods()
    {
        // _DSM: a UUID buffer picks the interface; function 0 returns a bitmap of the functions there are.
        var m = new Machine("""
            Method (_DSM, 4, Serialized)
            {
                If (Arg0 == ToUUID ("e5c937d0-3553-4d7a-9117-ea4d19c3434d"))
                {
                    Switch (ToInteger (Arg2))
                    {
                        Case (0) { Return (Buffer () { 0x03 }) }
                        Case (1) { Return (DerefOf (Arg3 [0]) + DerefOf (Arg3 [1])) }
                    }
                }
                Return (Buffer () { 0 })
            }
            """);
        byte[] uuid = [0xD0, 0x37, 0xC9, 0xE5, 0x53, 0x35, 0x7A, 0x4D, 0x91, 0x17, 0xEA, 0x4D, 0x19, 0xC3, 0x43, 0x4D];
        var noArgs = new AmlPackage([]);
        Assert.Equal(new byte[] { 3 }, m.Buffer("_DSM", new AmlBuffer(uuid), new AmlInteger(1), new AmlInteger(0), noArgs));
        Assert.Equal(7UL, m.Integer("_DSM", new AmlBuffer(uuid), new AmlInteger(1), new AmlInteger(1), new AmlPackage([new AmlInteger(3), new AmlInteger(4)])));
        Assert.Equal(new byte[] { 0 }, m.Buffer("_DSM", new AmlBuffer(new byte[16]), new AmlInteger(1), new AmlInteger(0), noArgs));
    }

    [Fact]
    public void LoopsOverPackagesWithIndexAndSizeOf()
    {
        var m = new Machine("""
            Name (TBL0, Package () { Package () { 1, "a" }, Package () { 2, "b" }, Package () { 3, "c" } })
            Method (FIND, 1)
            {
                Local0 = 0
                Local1 = SizeOf (TBL0)
                While (Local0 < Local1)
                {
                    Local2 = DerefOf (TBL0 [Local0])
                    If (DerefOf (Local2 [0]) == Arg0) { Return (DerefOf (Local2 [1])) }
                    Local0++
                }
                Return ("none")
            }
            """);
        Assert.Equal("b", m.String("FIND", new AmlInteger(2)));
        Assert.Equal("none", m.String("FIND", new AmlInteger(7)));
    }

    [Fact]
    public void ResourceTemplatesBuiltAtRuntime()
    {
        // A host bridge's _CRS: a template whose windows' fields are filled from registers.
        var m = new Machine("""
            OperationRegion (REGS, SystemMemory, 0x5000, 0x10)
            Field (REGS, DWordAcc, NoLock, Preserve) { BASE, 32, SIZE, 32 }
            Method (_CRS, 0, Serialized)
            {
                Name (CRS0, ResourceTemplate ()
                {
                    DWordMemory (ResourceProducer, PosDecode, MinFixed, MaxFixed, Cacheable, ReadWrite,
                        0, 0, 0, 0, 0, , , MEM0)
                })
                CreateDWordField (CRS0, \_CRS.MEM0._MIN, MIN0)
                CreateDWordField (CRS0, \_CRS.MEM0._MAX, MAX0)
                CreateDWordField (CRS0, \_CRS.MEM0._LEN, LEN0)
                MIN0 = BASE
                LEN0 = SIZE
                MAX0 = MIN0 + LEN0 - 1
                Return (CRS0)
            }
            """);
        m.Host.WriteMemory(0x5000, 4, 0xC000_0000);
        m.Host.WriteMemory(0x5004, 4, 0x1000_0000);
        byte[] crs = m.Buffer("_CRS");
        Assert.Equal(0x87, crs[0]);  // a DWord address space descriptor
        Assert.Equal(0xC000_0000u, BitConverter.ToUInt32(crs, 10));
        Assert.Equal(0xCFFF_FFFFu, BitConverter.ToUInt32(crs, 14));
        Assert.Equal(0x1000_0000u, BitConverter.ToUInt32(crs, 22));
    }
}
