using Csosc.CodeGen;

namespace Csosc.Tests.CodeGen;

/// <summary>[Csos.Hardware.ProcessorStatic] fields: one copy each processor, in the block its register points at.</summary>
public partial class CodeGenTests
{
    private const string ProcessorStaticFields = """
        enum Color : byte { Red = 1, Blue = 7 }

        static class PerProcessor
        {
            [Csos.Hardware.ProcessorStatic] public static sbyte Small;
            [Csos.Hardware.ProcessorStatic] public static ushort Short;
            [Csos.Hardware.ProcessorStatic] public static int Int;
            [Csos.Hardware.ProcessorStatic] public static long Long;
            [Csos.Hardware.ProcessorStatic] public static bool Flag;
            [Csos.Hardware.ProcessorStatic] public static Color Color;
            [Csos.Hardware.ProcessorStatic] public static float Single;
            [Csos.Hardware.ProcessorStatic] public static double Double;
            [Csos.Hardware.ProcessorStatic] public static string Text;
            [Csos.Hardware.ProcessorStatic] public static int* Pointer;
        }
        """;

    // Run natively (lli can't point a register at the block): the test programs' _start points
    // GS's base, x18 or tp at the boot block, as a kernel would.
    [Theory, InlineData(Unwinder.Csos), InlineData(Unwinder.CsosAArch64), InlineData(Unwinder.CsosRiscV64)]
    public void ProcessorStaticsLiveInTheBlockTheRegisterPointsAt(Unwinder unwinder) => AssertReturns(unwinder, 0, ProcessorStaticFields + """
        static int Run()
        {
            int fails = 0;
            if (PerProcessor.Int != 0 || PerProcessor.Text != null || PerProcessor.Flag) fails |= 1;
            PerProcessor.Small = -5;
            PerProcessor.Short = 60000;
            PerProcessor.Int = 123456;
            PerProcessor.Long = 1L << 40;
            PerProcessor.Flag = true;
            PerProcessor.Color = Color.Blue;
            PerProcessor.Single = 1.5f;
            PerProcessor.Double = -2.25;
            PerProcessor.Text = "per processor";
            int local = 9;
            PerProcessor.Pointer = &local;
            if (PerProcessor.Small != -5 || PerProcessor.Short != 60000 || PerProcessor.Int != 123456 || PerProcessor.Long != 1L << 40) fails |= 2;
            if (!PerProcessor.Flag || PerProcessor.Color != Color.Blue || PerProcessor.Single != 1.5f || PerProcessor.Double != -2.25) fails |= 4;
            if (PerProcessor.Text != "per processor" || *PerProcessor.Pointer != 9) fails |= 8;

            // In the boot block, which holds its own address first.
            byte* block = (byte*)Csos.Runtime.ProcessorStatics.BootBlock;
            byte* address = (byte*)System.Runtime.CompilerServices.Unsafe.AsPointer(ref PerProcessor.Int);
            if (*(byte**)block != block || address <= block || address >= block + Csos.Runtime.ProcessorStatics.Size) fails |= 16;
            if (*(int*)address != 123456) fails |= 32;

            // Through a reference too.
            ref int reference = ref PerProcessor.Int;
            reference = 77;
            if (PerProcessor.Int != 77 || Interlocked.Increment(ref PerProcessor.Long) != (1L << 40) + 1) fails |= 64;
            return fails;
        }
        """);

    [Theory, InlineData(Unwinder.Csos), InlineData(Unwinder.CsosAArch64), InlineData(Unwinder.CsosRiscV64)]
    public void AnotherProcessorsCopyIsReachedThroughItsBlock(Unwinder unwinder) => AssertReturns(unwinder, 0, ProcessorStaticFields + """
        static int Run()
        {
            int fails = 0;
            // Another processor's block: zeroed, but for its own address.
            byte* raw = stackalloc byte[(int)Csos.Runtime.ProcessorStatics.Size + 16];
            void* other = (void*)(((nuint)raw + 15) & ~(nuint)15);
            Csos.Runtime.ProcessorStatics.Initialize(other);
            if (*(void**)other != other) fails |= 1;

            PerProcessor.Int = 5;
            PerProcessor.Text = "mine";
            ProcessorStaticsOn(other) = 7;
            Csos.Runtime.ProcessorStatics.On(other, ref PerProcessor.Text) = "theirs";
            if (PerProcessor.Int != 5 || PerProcessor.Text != "mine") fails |= 2;
            if (ProcessorStaticsOn(other) != 7 || Csos.Runtime.ProcessorStatics.On(other, ref PerProcessor.Text) != "theirs") fails |= 4;
            // The boot block's copy is this processor's.
            if (Csos.Runtime.ProcessorStatics.On(Csos.Runtime.ProcessorStatics.BootBlock, ref PerProcessor.Int) != 5) fails |= 8;
            if (Interlocked.Add(ref Csos.Runtime.ProcessorStatics.On(other, ref PerProcessor.Long), 3) != 3 || PerProcessor.Long != 0) fails |= 16;
            return fails;
        }

        static ref int ProcessorStaticsOn(void* block) => ref Csos.Runtime.ProcessorStatics.On(block, ref PerProcessor.Int);
        """);

    [Fact]
    public void AnotherProcessorsCopyNeedsTheFieldItself()
    {
        var exception = Assert.Throws<CompilationException>(() => CompileToIR(ProcessorStaticFields + """
            static int Run() => On(Csos.Runtime.ProcessorStatics.BootBlock, ref PerProcessor.Int);
            static int On(void* block, ref int field) => Csos.Runtime.ProcessorStatics.On(block, ref field);
            """));
        Assert.Contains("isn't to a [ProcessorStatic] field itself", exception.Message);
    }

    [Theory]
    [InlineData("x86_64-unknown-none-elf", @"movl %gs:\d+, \$0", @"movb \$0, %gs:\d+", @"movsd %gs:\d+, \$0")]
    [InlineData("aarch64-unknown-none-elf", @"ldr \$\{0:w\}, \[x18, #\d+\]", @"strb \$\{0:w\}, \[x18, #\d+\]", @"ldr \$\{0:d\}, \[x18, #\d+\]")]
    [InlineData("riscv64-unknown-none-elf", @"lw \$0, \d+\(tp\)", @"sb \$0, \d+\(tp\)", @"fld \$0, \d+\(tp\)")]
    public void ProcessorStaticsAreOneInstructionRelativeToTheRegister(string triple, string loadInt, string storeByte, string loadDouble)
    {
        string ir = CompileToIRFor(triple, ProcessorStaticFields + """
            static int Run()
            {
                PerProcessor.Flag = true;
                return PerProcessor.Int + (int)PerProcessor.Double;
            }
            """);
        Assert.Matches(loadInt, ir);
        Assert.Matches(storeByte, ir);
        Assert.Matches(loadDouble, ir);
        Assert.Contains($"@{CodeGenerator.BootBlockSymbol} = global", ir);
        if (triple.StartsWith("aarch64"))
            Assert.Contains("\"target-features\"=\"+reserve-x18\"", ir);
    }

    [Fact]
    public void ProcessorStaticReferencesAreListedForTheCollector()
    {
        string ir = CompileToIR(ProcessorStaticFields + """
            static int Run()
            {
                PerProcessor.Text = "x";
                PerProcessor.Long = 1;
                Csos.Runtime.GC.ScanProcessorStatics(null);
                return PerProcessor.Int;
            }
            """);
        // One reference (Text, after the block's own address and Long): the count, then its offset.
        Assert.Contains("@\"<processor static references>\" = internal constant [2 x i32] [i32 1, i32 16]", ir);
    }

    [Theory]
    [InlineData("struct Pair { public int A, B; } [Csos.Hardware.ProcessorStatic] static Pair s_x; static int Run() => s_x.A;", "can't be read or written in one instruction")]
    [InlineData("static class C { [Csos.Hardware.ProcessorStatic] public static int X = 5; } static int Run() => C.X;", "can't have an initializer")]
    [InlineData("class C { [Csos.Hardware.ProcessorStatic] public int X; } static int Run() => new C().X;", "it isn't static")]
    public void ProcessorStaticsThatCantBeAreErrors(string program, string error)
    {
        var exception = Assert.Throws<CompilationException>(() => CompileToIR(program));
        Assert.Contains(error, exception.Message);
    }
}
