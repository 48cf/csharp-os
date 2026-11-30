using System.Runtime.InteropServices;
using Csosc.CodeGen;
using Csosc.Compilation;
using Csosc.LLVM;
using Csosc.TypeSystem;

namespace Csosc.Tests.CodeGen;

/// <summary>
/// Compiles C# programs end to end and runs them with lli. Each program gets Csos.Runtime and a
/// 1 MiB heap, and exports its entry as main; the test checks its return value (lli's exit
/// code, so 0 to 255).
/// </summary>
public partial class CodeGenTests
{
    private const string Prelude = """
        using System.Collections.Generic;
        using System.Runtime.InteropServices;
        using System.Threading;
        using System.Threading.Tasks;

        static unsafe partial class Program
        {
            [StructLayout(LayoutKind.Sequential, Size = 1 << 20)]
            struct HeapMemory { private long _first; }

            static HeapMemory s_heapMemory;

            [UnmanagedCallersOnly(EntryPoint = "main")]
            static int Main()
            {
                // The collector scans the stack from here down: Run's frame and everything it calls.
                long stackTop = 0;
                Csos.Runtime.GC.SetStackTop(&stackTop);
                fixed (HeapMemory* memory = &s_heapMemory)
                    Csos.Runtime.Heap.Init((byte*)memory, 1 << 20);
                return Run();
            }
        }

        """;

    [Fact]
    public void ReturnsAConstant() => AssertReturns(42, "static int Run() => 42;");

    [Fact]
    public void IntegerArithmetic() => AssertReturns(7 * 6 + 100 / 7 - 100 % 7 + (0x5A & 0x0F | 0x30 ^ 0x10), """
        static int Run() => Calc(7, 6, 100);
        static int Calc(int a, int b, int c) => a * b + c / a - c % a + (0x5A & 0x0F | 0x30 ^ 0x10);
        """);

    [Fact]
    public void LoopsAndLocals() => AssertReturns(55, """
        static int Run()
        {
            int sum = 0;
            for (int i = 1; i <= 10; i++)
                sum += i;
            return sum;
        }
        """);

    [Fact]
    public void Recursion() => AssertReturns(55, """
        static int Run() => Fibonacci(10);
        static int Fibonacci(int n) => n < 2 ? n : Fibonacci(n - 1) + Fibonacci(n - 2);
        """);

    [Fact]
    public void LongArithmetic() => AssertReturns(32 + 1, """
        static int Run()
        {
            long x = 1L << Forty();
            ulong big = ulong.MaxValue;
            return (int)(x >> 35) + (int)(big >> 63);
        }
        static int Forty() => 40;
        """);

    [Fact]
    public void UnsignedComparisonAndDivision() => AssertReturns(1 + 7, """
        static int Run()
        {
            uint a = Max();
            int greater = a > 5u ? 1 : 0;   // unsigned compare: 0xFFFFFFFF is large, not -1
            return greater + (int)((a / 2u) >> 28);
        }
        static uint Max() => 0xFFFFFFFF;
        """);

    [Fact]
    public void SmallIntegersWrapAndExtend() => AssertReturns(4 + 1 + 1, """
        static int Run()
        {
            byte b = Byte();
            b += 10;                        // wraps to 4
            sbyte s = SByte();              // -1 must stay negative when widened
            short sh = (short)Big();        // 65535 truncates to -1
            return b + (s < 0 ? 1 : 0) + (sh == -1 ? 1 : 0);
        }
        static byte Byte() => 250;
        static sbyte SByte() => -1;
        static int Big() => 65535;
        """);

    [Fact]
    public void BoolsAndChars() => AssertReturns('A' + 1 + 1, """
        static int Run()
        {
            char c = Letter();
            bool yes = IsUpper(c);
            return c + 1 + (yes ? 1 : 0);
        }
        static char Letter() => 'A';
        static bool IsUpper(char c) => c >= 'A' && c <= 'Z';
        """);

    [Fact]
    public void Switch() => AssertReturns(10 + 20 + 30 + 99, """
        static int Run() => Pick(0) + Pick(1) + Pick(2) + Pick(7);
        static int Pick(int n)
        {
            switch (n)
            {
                case 0: return 10;
                case 1: return 20;
                case 2: return 30;
                default: return 99;
            }
        }
        """);

    [Fact]
    public void ValuesLeftOnTheStackAcrossBranches() => AssertReturns(3 + 40, """
        static int Run() => Add(Choose(true), Choose(false));
        static int Choose(bool which) => which ? 3 : 40;   // the join point receives a value on the stack
        static int Add(int a, int b) => a + b;
        """);

    [Fact]
    public void FloatingPoint() => AssertReturns(10 + 3 + 1, """
        static int Run()
        {
            double d = Half(5);
            float f = (float)d;
            return (int)(d * 4) + (int)(f + 0.75f) + (d > 2.0 ? 1 : 0);
        }
        static double Half(int n) => n / 2.0;
        """);

    [Fact]
    public void FloatToIntConversionsSaturate() => AssertReturns(1 + 1 + 1, """
        static int Run()
        {
            double nan = Zero() / Zero();
            double huge = 1e20 * One();
            return ((int)nan == 0 ? 1 : 0) + ((int)huge == int.MaxValue ? 1 : 0) + ((int)-huge == int.MinValue ? 1 : 0);
        }
        static double Zero() => 0.0;
        static double One() => 1.0;
        """);

    [Fact]
    public void PointersAndRefs() => AssertReturns(7 + 7 + 11, """
        static int Run()
        {
            int x = 5;
            int* p = &x;
            *p = 7;                         // stores through a pointer to a local

            long bytes = 0x0102030405060708;
            byte* b = (byte*)&bytes;
            int second = b[1];              // pointer arithmetic: 7, little-endian

            int counter = 10;
            Increment(ref counter);
            return x + second + counter;
        }
        static void Increment(ref int value) => value++;
        """);

    [Fact]
    public void ShiftAmountsAreMaskedLikeDotNet() => AssertReturns(2 + 1, """
        static int Run() => (1 << Amount(33)) + (int)(1L << Amount(64));   // 33 & 31 = 1; 64 & 63 = 0
        static int Amount(int n) => n;
        """);

    [Theory, InlineData(Unwinder.Libgcc), InlineData(Unwinder.Csos), InlineData(Unwinder.CsosAArch64), InlineData(Unwinder.CsosRiscV64)]
    public void DivisionByZeroThrows(Unwinder unwinder) => AssertThrows(unwinder, "System.DivideByZeroException", """
        static int Test() => Divide(1, Zero());
        static int Divide(int a, int b) => a / b;
        static int Zero() => 0;
        """);

    [Theory, InlineData(Unwinder.Libgcc), InlineData(Unwinder.Csos), InlineData(Unwinder.CsosAArch64), InlineData(Unwinder.CsosRiscV64)]
    public void DividingMinValueByMinusOneThrows(Unwinder unwinder) => AssertThrows(unwinder, "System.OverflowException", """
        static int Test() => Divide(int.MinValue, MinusOne());
        static int Divide(int a, int b) => a / b;
        static int MinusOne() => -1;
        """);

    [Fact]
    public void UnsupportedFeaturesSaySo()
    {
        var error = Assert.Throws<NotSupportedException>(() => CompileToIR("""
            abstract class Visitor { public abstract int Visit<T>(T value); }
            class Counter : Visitor { public override int Visit<T>(T value) => 1; }
            static int Run()
            {
                Visitor visitor = new Counter();
                return visitor.Visit(5);
            }
            """));
        Assert.Contains("generic virtual methods", error.Message);
    }

    [Fact]
    public void FinallyBlocksRunOnTheWayOut() => AssertReturns(1 + (20 + 200 + 3 + 4000) % 256, """
        static int s_log;

        static int Run()
        {
            s_log = 0;
            int result = Early();                   // a return from inside try runs the finally block first
            Nested();
            return result + s_log % 256;
        }

        static int Early()
        {
            try { return 1; }
            finally { s_log += 20; }
        }

        static void Nested()
        {
            for (int i = 0; i < 3; i++)
            {
                try
                {
                    try
                    {
                        if (i == 1)
                            continue;               // leaves both try blocks: both finally blocks run
                        s_log += 100;
                    }
                    finally { s_log += 1; }         // every iteration, also the one that continues
                }
                finally { if (i == 2) s_log += 4000; }
            }
        }
        """);

    // Calls through a pointer (interface, virtual, delegate, function pointer) must say what the
    // callee's parameters are: on AArch64, a struct returned through a pointer has it in x8 only
    // if the call says sret, else every argument lands a register off.
    private const string IndirectCallsProgram = """
        struct Wide { public long A, B, C; }
        interface IMaker { Wide Make(long x); byte Small(int x); }
        class Maker : IMaker
        {
            public long Bias = 1;
            public virtual Wide Make(long x) => new Wide { A = x, B = x * 2, C = Bias };
            public byte Small(int x) => (byte)(x + 200);
        }
        static Wide MakeStatic(long x) => new Wide { A = x, B = 0, C = 3 };

        static int Run()
        {
            IMaker byInterface = new Maker();
            Maker byVirtual = new Maker();
            System.Func<long, Wide> byDelegate = byVirtual.Make;
            delegate*<long, Wide> byPointer = &MakeStatic;
            Wide a = byInterface.Make(10), b = byVirtual.Make(20), c = byDelegate(30), d = byPointer(40);
            int small = byInterface.Small(50);   // 250: zero-extended, not -6
            return (int)(a.A + a.B + a.C + b.A + c.A + d.A + d.C) + small - 300;
        }
        """;

    [Theory, InlineData(Unwinder.Libgcc), InlineData(Unwinder.Csos), InlineData(Unwinder.CsosAArch64), InlineData(Unwinder.CsosRiscV64)]
    public void StructsComeBackFromCallsThroughPointers(Unwinder unwinder) =>
        AssertReturns(unwinder, 10 + 20 + 1 + 20 + 30 + 40 + 3 + 250 - 300, IndirectCallsProgram);

    [Fact]
    public void CallsThroughPointersSayTheirParametersAttributes()
    {
        string ir = CompileToIRFor("aarch64-unknown-linux-gnu", IndirectCallsProgram);
        Assert.Matches(@"call void %\w+\(ptr sret\(\[24 x i8\]\) %", ir);
        Assert.Matches(@"call zeroext i8 %\w+\(", ir);
    }

    [Theory, InlineData(Unwinder.Libgcc), InlineData(Unwinder.Csos), InlineData(Unwinder.CsosAArch64), InlineData(Unwinder.CsosRiscV64)]
    public void ExceptionsUnwindToTheirCatchClause(Unwinder unwinder) => AssertReturns(unwinder, (1 + 20 + 300 + 4000) % 256, """
        class AppException : System.Exception
        {
            public readonly int Code;
            public AppException(int code) { Code = code; }
        }
        class SpecificException : AppException { public SpecificException() : base(4000) { } }

        static int Run()
        {
            int result = 0;
            try { result += Deep(3, 0); }                           // nothing thrown: no handler runs
            catch (AppException) { result += 1000000; }
            try { result += Deep(3, 20); }
            catch (System.InvalidOperationException) { result += 1000000; }
            catch (AppException e) { result += e.Code; }            // through four frames, the first clause that matches
            try { Deep(0, 300); }
            catch (System.Exception e) { result += ((AppException)e).Code; }   // by a base class
            try { throw new SpecificException(); }
            catch (SpecificException e) { result += e.Code; }       // in the same frame
            catch (AppException) { result += 1000000; }
            return result % 256;
        }

        static int Deep(int depth, int code)
        {
            if (depth > 0)
                return Deep(depth - 1, code) + 1;
            if (code != 0)
                throw new AppException(code);
            return -2;
        }
        """);

    [Theory, InlineData(Unwinder.Libgcc), InlineData(Unwinder.Csos), InlineData(Unwinder.CsosAArch64), InlineData(Unwinder.CsosRiscV64)]
    public void FinallyBlocksRunWhileUnwinding(Unwinder unwinder) => AssertReturns(unwinder, 1234 % 256, """
        static int s_log;

        static int Run()
        {
            try { Outer(); }
            catch (System.Exception) { Log(4); }
            return s_log % 256;
        }

        static void Outer()
        {
            try { Inner(); }
            finally { Log(3); }                     // in a frame that doesn't catch
        }

        static void Inner()
        {
            try
            {
                try { throw new System.Exception(); }
                finally { Log(1); }
            }
            catch (System.InvalidOperationException) { Log(9); }   // doesn't match: on outwards
            finally { Log(2); }
        }

        static void Log(int step) => s_log = s_log * 10 + step;
        """);

    [Theory, InlineData(Unwinder.Libgcc), InlineData(Unwinder.Csos), InlineData(Unwinder.CsosAArch64), InlineData(Unwinder.CsosRiscV64)]
    public void UsingDisposesOnTheWayOutAndWhileUnwinding(Unwinder unwinder) => AssertReturns(unwinder, 12345 % 256, """
        static int s_log;

        // A ref struct can't implement IDisposable: using calls its Dispose by pattern.
        readonly ref struct Guard
        {
            private readonly int _step;
            public Guard(int step) => _step = step;
            public void Dispose() => Log(_step);
        }

        // using calls an IDisposable struct's Dispose through a constrained call, without boxing it.
        struct Resource : System.IDisposable
        {
            public int Step;
            public void Dispose() => Log(Step);
        }

        static int Run()
        {
            using (new Guard(2))
                Log(1);
            Early();
            try { Throws(); }
            catch (System.Exception) { Log(5); }
            return s_log % 256;
        }

        static int Early()
        {
            using var resource = new Resource { Step = 3 };
            return 0;
        }

        static void Throws()
        {
            using var guard = new Guard(4);
            throw new System.Exception();
        }

        static void Log(int step) => s_log = s_log * 10 + step;
        """);

    [Theory, InlineData(Unwinder.Libgcc), InlineData(Unwinder.Csos), InlineData(Unwinder.CsosAArch64), InlineData(Unwinder.CsosRiscV64)]
    public void ExceptionsInHandlersAndFinallyBlocks(Unwinder unwinder) => AssertReturns(unwinder, (1 + 20 + 300) % 256, """
        class First : System.Exception { }
        class Second : System.Exception { }

        static int Run()
        {
            int result = 0;
            try
            {
                try { throw new First(); }
                catch (First) { throw new Second(); }      // escapes its own try block's clauses
                catch (Second) { result += 1000; }
            }
            catch (Second) { result += 1; }

            try
            {
                try { throw new First(); }
                finally { throw new Second(); }            // replaces the First
            }
            catch (First) { result += 1000; }
            catch (Second) { result += 20; }

            try
            {
                try { throw new First(); }
                catch (First)
                {
                    try { throw new Second(); }            // caught inside the handler
                    catch (Second) { result += 100; }
                    throw;                                 // still the First
                }
            }
            catch (First) { result += 200; }
            return result % 256;
        }
        """);

    [Theory, InlineData(Unwinder.Libgcc), InlineData(Unwinder.Csos), InlineData(Unwinder.CsosAArch64), InlineData(Unwinder.CsosRiscV64)]
    public void RethrowKeepsTheException(Unwinder unwinder) => AssertReturns(unwinder, 7 + 7 + 1, """
        class Coded : System.Exception
        {
            public readonly int Code;
            public Coded(int code) { Code = code; }
        }

        static int Run()
        {
            int result = 0;
            System.Exception caught = null;
            try
            {
                try { throw new Coded(7); }
                catch (System.Exception e) { caught = e; result += ((Coded)e).Code; throw; }
            }
            catch (Coded e) { result += e.Code + (e == caught ? 1 : 0); }
            return result;
        }
        """);

    [Theory, InlineData(Unwinder.Libgcc), InlineData(Unwinder.Csos), InlineData(Unwinder.CsosAArch64), InlineData(Unwinder.CsosRiscV64)]
    public void Filters(Unwinder unwinder) => AssertReturns(unwinder, (10 + 200 + 3000 + 40000 + 7) % 256, """
        class Coded : System.Exception
        {
            public readonly int Code;
            public Coded(int code) { Code = code; }
        }

        static int s_filterRuns;

        static int Run()
        {
            int result = 0;
            result += Classify(1);                  // the first filter says yes
            result += Classify(2);                  // the first says no, the second yes
            result += Classify(3);                  // neither: the plain catch clause
            try { Classify(4); }                    // none in Classify: thrown on to here
            catch (Coded e) when (e.Code == 4) { result += 40000; }
            return (result + s_filterRuns) % 256;   // 1 + 2 + 2 + 2 calls to Check
        }

        static int Classify(int code)
        {
            int ten = 10;
            try { throw new Coded(code); }
            catch (Coded e) when (Check(e.Code == 1)) { return ten; }         // a filter using a local
            catch (Coded e) when (Check(e.Code == 2)) { return 200; }
            catch (Coded e) when (e.Code != 4) { return 3000; }
        }

        static bool Check(bool condition)
        {
            s_filterRuns++;
            return condition;
        }
        """);

    [Theory, InlineData(Unwinder.Libgcc), InlineData(Unwinder.Csos), InlineData(Unwinder.CsosAArch64), InlineData(Unwinder.CsosRiscV64)]
    public void AFilterThatThrowsSaysNo(Unwinder unwinder) => AssertReturns(unwinder, 2, """
        static int Run()
        {
            try { throw new System.Exception(); }
            catch (System.Exception) when (Fails()) { return 1; }
            catch (System.Exception) { return 2; }
        }

        static bool Fails() => throw new System.InvalidOperationException();
        """);

    [Theory, InlineData(Unwinder.Libgcc), InlineData(Unwinder.Csos), InlineData(Unwinder.CsosAArch64), InlineData(Unwinder.CsosRiscV64)]
    public void FaultBlocksRunOnlyForExceptions(Unwinder unwinder) => AssertReturns(unwinder, 1 + 2 + 10 + 1 + 100 + 10, """
        static int s_log;

        // C# compiles an iterator's finally into its MoveNext's fault block (and its Dispose).
        static System.Collections.Generic.IEnumerable<int> Numbers(bool fail)
        {
            try
            {
                yield return 1;
                yield return fail ? Fail() : 2;
            }
            finally { s_log += 10; }
        }

        static int Fail() => throw new System.InvalidOperationException();

        static int Run()
        {
            int sum = 0;
            foreach (int n in Numbers(false))
                sum += n;
            try
            {
                foreach (int n in Numbers(true))
                    sum += n;
            }
            catch (System.InvalidOperationException) { sum += 100; }
            return sum + s_log;
        }
        """);

    [Theory, InlineData(Unwinder.Libgcc), InlineData(Unwinder.Csos), InlineData(Unwinder.CsosAArch64), InlineData(Unwinder.CsosRiscV64)]
    public void ThrowingManyTimes(Unwinder unwinder) => AssertReturns(unwinder, 1000 % 256, """
        static int Run()
        {
            var reused = new System.Exception();
            int caught = 0;
            for (int i = 0; i < 1000; i++)
            {
                try { if (i % 2 == 0) throw reused; else throw new System.Exception(); }
                catch (System.Exception) { caught++; }
            }
            return caught % 256;
        }
        """);

    [Theory, InlineData(Unwinder.Libgcc), InlineData(Unwinder.Csos), InlineData(Unwinder.CsosAArch64), InlineData(Unwinder.CsosRiscV64)]
    public void CatchAll(Unwinder unwinder) => AssertReturns(unwinder, 3, """
        static int Run()
        {
            int result = 0;
            try { throw new System.InvalidOperationException(); }
            catch { result += 1; }
            try { Fail(); }
            catch { result += 2; }
            return result;
        }
        static void Fail() => throw new System.NotSupportedException();
        """);

    [Theory, InlineData(Unwinder.Libgcc), InlineData(Unwinder.Csos), InlineData(Unwinder.CsosAArch64), InlineData(Unwinder.CsosRiscV64)]
    public void NullReferencesThrow(Unwinder unwinder) => AssertReturns(unwinder, 1 + 2 + 4 + 8 + 16 + 32 + 64, """
        class Box { public int Value; public virtual int Get() => Value; public int Plain() => 5; }
        interface IThing { int Do(); }

        static int Run()
        {
            Box box = Null<Box>();
            int result = 0;
            try { result += box.Value; } catch (System.NullReferenceException) { result += 1; }
            try { box.Value = 1; } catch (System.NullReferenceException) { result += 2; }
            try { result += box.Get(); } catch (System.NullReferenceException) { result += 4; }
            try { result += box.Plain(); } catch (System.NullReferenceException) { result += 8; }   // callvirt checks, even when it calls directly
            try { result += Null<int[]>().Length; } catch (System.NullReferenceException) { result += 16; }
            try { result += Null<IThing>().Do(); } catch (System.NullReferenceException) { result += 32; }
            try { result += (int)Null<object>(); } catch (System.NullReferenceException) { result += 64; }
            return result;
        }

        static T Null<T>() where T : class => null;
        """);

    [Theory, InlineData(Unwinder.Libgcc), InlineData(Unwinder.Csos), InlineData(Unwinder.CsosAArch64), InlineData(Unwinder.CsosRiscV64)]
    public void ThrowingNullThrowsNullReferenceException(Unwinder unwinder) => AssertThrows(unwinder, "System.NullReferenceException", """
        static int Test() => throw Null();
        static System.Exception Null() => null;
        """);

    [Theory, InlineData(Unwinder.Libgcc), InlineData(Unwinder.Csos), InlineData(Unwinder.CsosAArch64), InlineData(Unwinder.CsosRiscV64)]
    public void RunningOutOfMemoryThrows(Unwinder unwinder) => AssertReturns(unwinder, 1, """
        class Big { public long A, B, C, D, E, F, G; public Big Next; }

        static int Run()
        {
            int count = 0;
            Big all = null; // all of them stay alive
            try
            {
                while (true)
                {
                    all = new Big { Next = all };
                    count++;
                }
            }
            catch (System.OutOfMemoryException e) { return count > 100 && e.Message.Length > 0 ? 1 : 2; }
        }
        """);

    [Theory, InlineData(Unwinder.Libgcc), InlineData(Unwinder.Csos), InlineData(Unwinder.CsosAArch64), InlineData(Unwinder.CsosRiscV64)]
    public void UnhandledExceptionsStopTheProgram(Unwinder unwinder) => AssertTraps(unwinder, """
        static int Run()
        {
            try { Fail(); }
            catch (System.InvalidOperationException) { return 1; }
            finally { }
            return 2;
        }
        static void Fail() => throw new System.NotSupportedException();
        """);

    [Theory, InlineData(Unwinder.Libgcc), InlineData(Unwinder.Csos), InlineData(Unwinder.CsosAArch64), InlineData(Unwinder.CsosRiscV64)]
    public void TheUnhandledExceptionHandlerGetsTheException(Unwinder unwinder) => AssertReturns(unwinder, 42, """
        [DllImport("*", EntryPoint = "exit")]
        static extern void Exit(int status);

        static int Run()
        {
            Csos.Runtime.Exceptions.UnhandledExceptionHandler = &OnUnhandled;
            throw new System.NotSupportedException("boom");
        }

        static void OnUnhandled(System.Exception e) => Exit(e.Message.Length == 4 && e is System.NotSupportedException ? 42 : 1);
        """);

    [Theory, InlineData(Unwinder.Libgcc), InlineData(Unwinder.Csos), InlineData(Unwinder.CsosAArch64), InlineData(Unwinder.CsosRiscV64)]
    public void RegistersSurviveUnwinding(Unwinder unwinder) => AssertReturns(unwinder, 42, """
        class Coded : System.Exception
        {
            public readonly int Code;
            public Coded(int code) { Code = code; }
        }

        // Optimized (as the native build is), the locals live in registers across the calls
        // that throw: the unwinder has to restore the ones calls preserve.
        static int Run()
        {
            long a = Seed(1), b = Seed(2), c = Seed(3), d = Seed(4), e = Seed(5), f = Seed(6);
            long caught = 0;
            for (int i = 0; i < 20; i++)
            {
                try { Deep(i % 5, i); }
                catch (Coded x) { caught += x.Code; }
                a += b; b += c; c += d; d += e; e += f; f += a;
            }
            long a2 = 1, b2 = 2, c2 = 3, d2 = 4, e2 = 5, f2 = 6;
            for (int i = 0; i < 20; i++)
            {
                a2 += b2; b2 += c2; c2 += d2; d2 += e2; e2 += f2; f2 += a2;
            }
            return a == a2 && b == b2 && c == c2 && d == d2 && e == e2 && f == f2 && caught == 102 ? 42 : 1;
        }

        static long Seed(int value) => value;

        // Throws from depth frames down, each with its own registers in use (from depths 0 to 2:
        // the i that throw add up to 102); depth 3 returns, so 4 doesn't throw either.
        static int Deep(int depth, int code)
        {
            int local = code * 3;
            if (depth == 3)
                return local;
            if (depth > 0)
                return Deep(depth - 1, code) + local;
            throw new Coded(code);
        }
        """);

    [Theory, InlineData(Unwinder.Libgcc), InlineData(Unwinder.Csos), InlineData(Unwinder.CsosAArch64), InlineData(Unwinder.CsosRiscV64)]
    public void UnwindingThroughManyFrames(Unwinder unwinder) => AssertReturns(unwinder, 200 % 256, """
        static int s_finallyRuns;

        static int Run()
        {
            try { Recurse(200); }
            catch (System.InvalidOperationException) { }
            return s_finallyRuns % 256;
        }

        static void Recurse(int depth)
        {
            if (depth == 0)
                throw new System.InvalidOperationException();
            try { Recurse(depth - 1); }
            finally { s_finallyRuns++; }
        }
        """);

    [Fact]
    public void OnlyFunctionsWithTryBlocksGetLandingPads()
    {
        string ir = CompileToIR("""
            static int Run()
            {
                try { return Plain(); }
                catch (System.Exception) { return 2; }
            }
            static int Plain() => 1;
            """);
        Assert.Matches(@"define internal i32 @""Program.Run\(\)""\(\) uwtable ""no-builtins"" personality ptr @""Csos.Runtime.Exceptions.Personality", ir);
        Assert.Matches(@"define internal i32 @""Program.Plain\(\)""\(\) uwtable ""no-builtins"" \{", ir);
        Assert.Contains(@"catch ptr @""System.Exception.<TypeInfo>""", ir);
        Assert.Equal(1, LLVMTools.Interpret(ir));
    }

    [Fact]
    public void StaticFields() => AssertReturns(7, """
        static int s_counter;
        static int Run()
        {
            s_counter = 5;
            Bump();
            Bump();
            return s_counter;
        }
        static void Bump() => s_counter++;
        """);

    [Fact]
    public void StaticConstructorsRunOnceBeforeFirstUse() => AssertReturns(40 + 40 + 1, """
        static int Run() => Config.Value + Config.Value + Config.InitCount;

        static class Config
        {
            public static int Value = Init();
            public static int InitCount;
            static int Init() { InitCount++; return 40; }
        }
        """);

    [Fact]
    public void ExplicitStaticConstructorsRunBeforeTheTypesStaticMethods() => AssertReturns(122, """
        public static int s_order;
        static int Run()
        {
            Log.Touch();
            Log.Touch();
            return s_order;
        }

        static class Log
        {
            static Log() { s_order = s_order * 10 + 1; }
            public static void Touch() { s_order = s_order * 10 + 2; }
        }
        """);

    [Fact]
    public void SimpleStaticConstructorsRunAtCompileTime()
    {
        string ir = CompileToIR("""
            static int s_answer = 40 + Two();
            static int Two() => 2;
            static int Run() => s_answer;
            """);
        Assert.Contains("@Program.s_answer = internal global i32 42", ir);
        Assert.DoesNotContain("<run cctor>", ir);
        Assert.DoesNotContain("Program..cctor", ir);
        Assert.Equal(42, LLVMTools.Interpret(ir));
    }

    [Fact]
    public void LoopsCallsAndStructsRunAtCompileTime()
    {
        string ir = CompileToIR("""
            struct Point
            {
                public int X, Y;
                public Point(int x, int y) { X = x; Y = y; }
            }

            static readonly Point s_origin = new Point(3, 4);
            static readonly int s_sum = SumTo(10);
            static readonly double s_half = 0.5 * Two();

            static int SumTo(int n)
            {
                int sum = 0;
                for (int i = 1; i <= n; i++)
                    sum += i;
                return sum;
            }
            static int Two() => 2;

            static int Run() => s_origin.X * 10 + s_origin.Y + s_sum + (int)s_half;
            """);
        Assert.Contains("@Program.s_origin = internal global [8 x i8] c\"\\03\\00\\00\\00\\04\\00\\00\\00\"", ir);
        Assert.Contains("@Program.s_sum = internal global i32 55", ir);
        Assert.DoesNotContain("<run cctor>", ir);
        Assert.Equal(34 + 55 + 1, LLVMTools.Interpret(ir));
    }

    [Fact]
    public void GenericCodeRunsAtCompileTime()
    {
        string ir = CompileToIR("""
            struct Pair<T>
            {
                public T A, B;
                public Pair(T a, T b) { A = a; B = b; }
            }

            static class Limits<T>
            {
                public static readonly int Count = Sum(new Pair<int>(3, 4)) + Identity(10);
            }

            static int Sum(Pair<int> pair) => pair.A + pair.B;
            static T Identity<T>(T value) => value;

            static int Run() => Limits<long>.Count;
            """);
        Assert.Contains("@\"Program.Limits<long>.Count\" = internal global i32 17", ir);
        Assert.DoesNotContain("<run cctor>", ir);
        Assert.Equal(17, LLVMTools.Interpret(ir));
    }

    [Fact]
    public void PointerConstantsRunAtCompileTime()
    {
        string ir = CompileToIR("""
            static byte* s_vga = (byte*)0xB8000;
            static int Run() => (int)((nuint)s_vga >> 12);
            """);
        Assert.Contains("inttoptr (i64 753664 to ptr)", ir);
        Assert.Equal(0xB8, LLVMTools.Interpret(ir));
    }

    [Fact]
    public void ReadonlyStaticsOfPreinitializedTypesCanBeRead()
    {
        string ir = CompileToIR("""
            static class B { public static readonly int Y = 10; }
            static class A { public static readonly int X = B.Y * 2; }
            static int Run() => A.X;
            """);
        Assert.DoesNotContain("<run cctor>", ir);
        Assert.Equal(20, LLVMTools.Interpret(ir));
    }

    [Fact]
    public void ReadingAnotherTypesChangeableStaticKeepsTheConstructorAtRunTime()
    {
        // Run at compile time, Late.Value would be 1; it must see s_counter as it is at first use.
        string ir = CompileToIR("""
            public static int s_counter;
            static class Late { public static int Value = Program.s_counter + 1; }
            static int Run()
            {
                s_counter = 5;
                return Late.Value;
            }
            """);
        Assert.Contains("<run cctor>", ir);
        Assert.Equal(6, LLVMTools.Interpret(ir));
    }

    [Fact]
    public void StaticConstructorsRunThroughTheRuntimesLockAndSeeTheirOwnTypeAsItIs()
    {
        // The constructor uses its own type's statics (through Other): the thread running it doesn't
        // wait for itself, but sees First still 0, as in .NET.
        string ir = CompileToIR("""
            public static int s_seen = -1;
            static class Cycle
            {
                public static int First = Other.Read() + 10;
                public static int Second = First + 1;
            }
            static class Other
            {
                public static int Read() { Program.s_seen = Cycle.First; return 5; }
            }
            static int Run() => Cycle.Second * 10 + s_seen;
            """);
        Assert.Matches(@"load atomic i64, ptr @""Program.Cycle.<cctor state>"" acquire, align 8", ir);
        Assert.Contains("call void @\"Csos.Runtime.StaticConstructors.Run(", ir);
        Assert.Equal(16 * 10 + 0, LLVMTools.Interpret(ir));
    }

    [Theory, InlineData(Unwinder.Libgcc), InlineData(Unwinder.Csos), InlineData(Unwinder.CsosAArch64), InlineData(Unwinder.CsosRiscV64)]
    public void StaticConstructorsThatWouldThrowRunAtRunTime(Unwinder unwinder) => AssertThrows(unwinder, "System.DivideByZeroException", """
        static class Bad
        {
            public static int Value = One() / Zero();
            static int One() => 1;
            static int Zero() => 0;
        }
        // (.NET would wrap it in a TypeInitializationException.)
        static int Test() => Bad.Value;
        """);

    [Fact]
    public void StaticConstructorsThatRunTooLongRunAtRunTime()
    {
        string ir = CompileToIR("""
            static class Forever
            {
                public static int X = Loop();
                static int Loop() { while (true) { } }
            }
            static int Run() => Zero() == 1 ? Forever.X : 3;
            static int Zero() => 0;
            """);
        Assert.Contains("<run cctor>", ir);
        Assert.Equal(3, LLVMTools.Interpret(ir));
    }

    [Fact]
    public void StructsAreValues() => AssertReturns(30 + 21 + 20 + 30, """
        struct Point
        {
            public int X, Y;
            public Point(int x, int y) { X = x; Y = y; }
            public int Sum() => X + Y;
        }

        static Point Make(int a) => new Point(a, a * 2);
        static Point Twice(Point p) { p.X *= 2; p.Y *= 2; return p; }

        static int Run()
        {
            var p = Make(10);       // returned through a hidden pointer
            var q = p;              // a copy
            q.X = 1;
            int doubledX = Twice(p).X;
            return p.Sum() + q.Sum() + doubledX + p.Sum();   // Twice changed its own copy, not p
        }
        """);

    [Fact]
    public void PointersToStructs() => AssertReturns(41, """
        struct Point { public int X, Y; }

        static int Run()
        {
            Point p = default;
            p.X = 1;
            Point* pp = &p;
            pp->Y = 40;
            return pp->X + p.Y;
        }
        """);

    [Fact]
    public void StructLayouts() => AssertReturns(5 + 8 + 0x44 + 0x11 + 1 + 2, """
        [StructLayout(LayoutKind.Sequential, Pack = 1)]
        struct Packed { public byte A; public int B; }

        struct Natural { public byte A; public int B; }

        [StructLayout(LayoutKind.Explicit)]
        struct Overlay
        {
            [FieldOffset(0)] public uint Whole;
            [FieldOffset(0)] public byte Low;
            [FieldOffset(3)] public byte High;
        }

        enum Small : byte { One = 1 }
        struct WithEnum { public Small A; public Small B; }

        static int Run()
        {
            var overlay = new Overlay { Whole = 0x11223344 };
            var packed = new Packed { A = 1, B = 300 };   // B is misaligned, at offset 1
            return sizeof(Packed) + sizeof(Natural) + overlay.Low + overlay.High
                + (packed.B == 300 ? 1 : 0) + sizeof(WithEnum);
        }
        """);

    [Fact]
    public void TheRuntimeHeapAllocates() => AssertReturns(1 + 2 + 4 + 8 + 16, """
        static int Run()
        {
            byte* a = (byte*)Csos.Runtime.Heap.Alloc(10);
            byte* b = (byte*)Csos.Runtime.Heap.Alloc(1);
            byte* c = (byte*)Csos.Runtime.Heap.Alloc(100 * 1024);  // a large object: spans of its own
            byte* d = (byte*)Csos.Runtime.Heap.Alloc(64 << 20);    // more than there is
            int result = 0;
            if (b - a == 16)                                       // one size class: cells in a row
                result |= 1;
            if (((nuint)a & 15) == 0 && ((nuint)c & 15) == 0)
                result |= 2;
            if (c[0] == 0 && c[100 * 1024 - 1] == 0)
                result |= 4;
            if (d == null)
                result |= 8;
            if (Csos.Runtime.Heap.Used >= 100 * 1024 + 32)
                result |= 16;
            return result;
        }
        """);

    [Fact]
    public void Objects() => AssertReturns(121, """
        class Counter
        {
            private int _count;
            public Counter(int start) { _count = start; }
            public void Increment() => _count++;
            public int Count => _count;
        }

        static int Run()
        {
            var a = new Counter(10);
            var b = new Counter(0);
            a.Increment();
            a.Increment();
            b.Increment();
            return a.Count * 10 + b.Count;
        }
        """);

    [Fact]
    public void VirtualCalls() => AssertReturns(13 + 9 + 100 + 4 + 50, """
        abstract class Shape
        {
            public abstract int Area();
            public virtual int Sides() => 0;
            public int Describe() => Area() + Sides();
        }

        class Square : Shape
        {
            private int _side;
            public Square(int side) { _side = side; }
            public override int Area() => _side * _side;
            public override int Sides() => 4;
        }

        class Triangle : Shape
        {
            public override int Area() => 6;
            public override int Sides() => base.Sides() + 3;
        }

        class Hidden : Square
        {
            public Hidden() : base(10) { }
            public new virtual int Sides() => 50;   // a new slot: through Shape, Sides is still Square's
        }

        static int Run()
        {
            Shape square = new Square(3);
            Shape triangle = new Triangle();
            Shape hidden = new Hidden();
            return square.Describe() + triangle.Describe() + hidden.Area() + hidden.Sides() + ((Hidden)hidden).Sides();
        }
        """);

    [Fact]
    public void Casts() => AssertReturns(1 + 10 + 4 + 1, """
        class Animal { }
        class Dog : Animal { public int Legs() => 4; }
        class Cat : Animal { }

        static int Run()
        {
            object pet = new Dog();
            int result = pet is Animal ? 1 : 0;
            result += pet is Cat ? 0 : 10;
            result += ((Dog)pet).Legs();
            result += (pet as Cat) == null ? 1 : 0;
            return result;
        }
        """);

    [Theory, InlineData(Unwinder.Libgcc), InlineData(Unwinder.Csos), InlineData(Unwinder.CsosAArch64), InlineData(Unwinder.CsosRiscV64)]
    public void InvalidCastsThrow(Unwinder unwinder) => AssertThrows(unwinder, "System.InvalidCastException", """
        class Animal { }
        class Dog : Animal { }
        class Cat : Animal { }
        static int Test()
        {
            object pet = new Dog();
            return ((Cat)pet) == null ? 1 : 2;
        }
        """);

    [Fact]
    public void Boxing() => AssertReturns(42 + 7 + 3 + 100, """
        enum Color { Red = 7 }
        struct Pair { public int A, B; }

        static int Run()
        {
            object number = 42;
            object color = Color.Red;
            object pair = new Pair { A = 1, B = 2 };
            int n = (int)number;
            var c = (Color)color;
            var p = (Pair)pair;
            return n + (int)c + p.A + p.B + (number is int ? 100 : 0) + (number is Color ? 1000 : 0);
        }
        """);

    [Theory, InlineData(Unwinder.Libgcc), InlineData(Unwinder.Csos), InlineData(Unwinder.CsosAArch64), InlineData(Unwinder.CsosRiscV64)]
    public void UnboxingTheWrongTypeThrows(Unwinder unwinder) => AssertThrows(unwinder, "System.InvalidCastException", """
        static int Test()
        {
            object number = 42;
            return (int)(long)number;
        }
        """);

    [Fact]
    public void StringLiterals()
    {
        string ir = CompileToIR("""
            static int Run() => Length("hello") + "hello"[1] + NonAscii("héllo");
            static int Length(string s) => s.Length;
            static int NonAscii(string s)
            {
                int count = 0;
                for (int i = 0; i < s.Length; i++)
                    if (s[i] > 127)
                        count++;
                return count;
            }
            """);
        // "hello" is used twice but becomes one constant object (its characters, after the length, are h, e, ...).
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(ir, @"i32 5, \[6 x i16\] \[i16 104, i16 101,"));
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(ir, @"i32 5, \[6 x i16\] \[i16 104, i16 233,"));
        Assert.Equal(5 + 'e' + 1, LLVMTools.Interpret(ir));
    }

    [Fact]
    public void Arrays() => AssertReturns(285 % 256 + 10 + 3 + 7 + 1, """
        struct Point { public int X, Y; }

        static int Run()
        {
            var squares = new int[10];
            for (int i = 0; i < squares.Length; i++)
                squares[i] = i * i;
            int sum = 0;
            for (int i = 0; i < squares.Length; i++)
                sum += squares[i];                   // 285

            var points = new Point[2];
            points[1].X = 3;                         // in place, through ldelema
            var bytes = new byte[] { 250, 10 };
            byte wrapped = (byte)(bytes[0] + bytes[1] + 1);   // 261 wraps to 5
            var names = new string[] { "a", null, "seven!!" };
            System.Array untyped = squares;

            return sum % 256 + untyped.Length + points[1].X + names[2].Length + (names[1] == null ? 1 : 0) + (wrapped - 5);
        }
        """);

    [Fact]
    public void JaggedArraysAndArraysOfObjects() => AssertReturns(6 + 42, """
        class Box { public int Value; }

        static int Run()
        {
            var grid = new int[3][];
            for (int i = 0; i < grid.Length; i++)
            {
                grid[i] = new int[i + 1];
                grid[i][i] = i + 1;
            }
            int diagonal = grid[0][0] + grid[1][1] + grid[2][2];

            var boxes = new Box[4];
            boxes[3] = new Box { Value = 42 };
            return diagonal + boxes[3].Value;
        }
        """);

    [Fact]
    public void ArrayCastsAndCovariance() => AssertReturns(1 + 1 + 10 + 1, """
        static int Run()
        {
            object[] objects = new string[2];   // covariance
            objects[0] = "fine";
            object numbers = new int[3];
            return (objects is string[] ? 1 : 0) + (numbers is int[] ? 1 : 0) + (numbers is long[] ? 0 : 10)
                + (((int[])numbers).Length == 3 ? 1 : 0);
        }
        """);

    [Theory, InlineData(Unwinder.Libgcc), InlineData(Unwinder.Csos), InlineData(Unwinder.CsosAArch64), InlineData(Unwinder.CsosRiscV64)]
    public void StoringTheWrongTypeIntoACovariantArrayThrows(Unwinder unwinder) => AssertThrows(unwinder, "System.ArrayTypeMismatchException", """
        static int Test()
        {
            object[] objects = new string[2];
            objects[1] = new object();
            return 0;
        }
        """);

    [Theory, InlineData(Unwinder.Libgcc), InlineData(Unwinder.Csos), InlineData(Unwinder.CsosAArch64), InlineData(Unwinder.CsosRiscV64)]
    public void IndexingOutOfRangeThrows(Unwinder unwinder) => AssertThrows(unwinder, "System.IndexOutOfRangeException", """
        static int Test() => Get(new int[10], 10);
        static int Get(int[] array, int index) => array[index];
        """);

    [Theory, InlineData(Unwinder.Libgcc), InlineData(Unwinder.Csos), InlineData(Unwinder.CsosAArch64), InlineData(Unwinder.CsosRiscV64)]
    public void NegativeIndicesThrow(Unwinder unwinder) => AssertThrows(unwinder, "System.IndexOutOfRangeException", """
        static int Test() => Get(new int[10], -1);
        static int Get(int[] array, int index) => array[index];
        """);

    [Theory, InlineData(Unwinder.Libgcc), InlineData(Unwinder.Csos), InlineData(Unwinder.CsosAArch64), InlineData(Unwinder.CsosRiscV64)]
    public void NegativeArrayLengthsThrow(Unwinder unwinder) => AssertThrows(unwinder, "System.OverflowException", """
        static int Test() => new int[MinusOne()].Length;
        static int MinusOne() => -1;
        """);

    [Fact]
    public void InterfaceCalls() => AssertReturns(9 + 6 + 100 + 4 + 7, """
        interface IShape
        {
            int Area();
            int Sides() => 0;                       // a default implementation
        }

        class Square : IShape
        {
            private int _side;
            public Square(int side) { _side = side; }
            public int Area() => _side * _side;     // implicit
            public int Sides() => 4;
        }

        class Triangle : IShape
        {
            int IShape.Area() => 6;                 // explicit; Sides comes from the interface
        }

        class BigSquare : Square                    // inherits Square's implementation
        {
            public BigSquare() : base(10) { }
        }

        struct Septagon : IShape                    // a struct, called boxed through a stub
        {
            public int Area() => 0;
            public int Sides() => 7;
        }

        static int Total(IShape shape) => shape.Area() + shape.Sides();

        static int Run()
        {
            IShape big = new BigSquare();
            return Total(new Square(3)) - 4 + Total(new Triangle()) + big.Area() + big.Sides() + Total(new Septagon());
        }
        """);

    [Fact]
    public void InterfaceInheritanceAndCasts() => AssertReturns(1 + 1 + 10 + 1 + 1, """
        interface INamed { int Name(); }
        interface IAnimal : INamed { int Legs(); }
        class Dog : IAnimal
        {
            public int Name() => 1;
            public int Legs() => 4;
        }
        class Rock { }

        static int Run()
        {
            object dog = new Dog();
            object rock = new Rock();
            int result = dog is IAnimal ? 1 : 0;
            result += dog is INamed ? 1 : 0;          // through IAnimal's base interface
            result += rock is INamed ? 0 : 10;
            result += ((INamed)dog).Name() + (rock as IAnimal == null ? 1 : 0);
            return result;
        }
        """);

    [Theory, InlineData(Unwinder.Libgcc), InlineData(Unwinder.Csos), InlineData(Unwinder.CsosAArch64), InlineData(Unwinder.CsosRiscV64)]
    public void InvalidInterfaceCastsThrow(Unwinder unwinder) => AssertThrows(unwinder, "System.InvalidCastException", """
        interface INamed { int Name(); }
        class Rock { }
        static int Test() => ((INamed)(object)new Rock()).Name();
        """);

    [Fact]
    public void Foreach() => AssertReturns(15 + 6, """
        class Countdown : System.Collections.IEnumerable
        {
            private readonly int _from;
            public Countdown(int from) { _from = from; }
            public System.Collections.IEnumerator GetEnumerator() => new Enumerator(_from);

            private class Enumerator : System.Collections.IEnumerator
            {
                private int _current;
                public Enumerator(int from) { _current = from + 1; }
                public object Current => _current;
                public bool MoveNext() => --_current > 0;
                public void Reset() { }
            }
        }

        static int Run()
        {
            int sum = 0;
            foreach (int n in new Countdown(5))      // through IEnumerable and IEnumerator, unboxing each
                sum += n;
            foreach (int n in new[] { 1, 2, 3 })     // over an array: a plain loop
                sum += n;
            return sum;
        }
        """);

    [Fact]
    public void GenericMethods() => AssertReturns(21 + 40 + 7 + 5 + 100, """
        struct Pair { public int A, B; }

        static T Identity<T>(T value) => value;
        static T Twice<T>(T value) => Identity(Identity(value));   // passes its own T on
        static T First<T>(T[] items) => items[0];
        static void Swap<T>(ref T a, ref T b)
        {
            T t = a;
            a = b;
            b = t;
        }

        static int Run()
        {
            int a = 1, b = 2;
            Swap(ref a, ref b);
            long big = Identity(40L);
            var pair = Identity(new Pair { A = 3, B = 4 });
            string s = Twice("hello");
            return a * 10 + b + (int)big + pair.A + pair.B + s.Length + First(new[] { 100 });
        }
        """);

    [Fact]
    public void GenericClassesGetACopyPerInstantiation()
    {
        string ir = CompileToIR("""
            class Stack<T>
            {
                private T[] _items = new T[2];
                private int _count;
                public int Count => _count;

                public void Push(T item)
                {
                    if (_count == _items.Length)
                    {
                        var bigger = new T[_items.Length * 2];
                        for (int i = 0; i < _count; i++)
                            bigger[i] = _items[i];
                        _items = bigger;
                    }
                    _items[_count++] = item;
                }

                public T Pop() => _items[--_count];
            }

            struct Point
            {
                public int X, Y;
                public Point(int x, int y) { X = x; Y = y; }
            }

            class Name
            {
                public string Value;
                public Name(string value) { Value = value; }
            }

            static int Run()
            {
                var ints = new Stack<int>();
                for (int i = 1; i <= 10; i++)
                    ints.Push(i);
                int sum = 0;
                while (ints.Count > 0)
                    sum += ints.Pop();
                var points = new Stack<Point>();
                points.Push(new Point(1, 2));
                points.Push(new Point(30, 40));
                points.Push(new Point(5, 6));
                points.Pop();
                var point = points.Pop();
                var names = new Stack<Name>();
                names.Push(new Name("abc"));
                names.Push(new Name("de"));
                return sum + point.X + point.Y + names.Pop().Value.Length + names.Count;
            }
            """);
        Assert.Equal(55 + 70 + 2 + 1, LLVMTools.Interpret(ir));
        Assert.Contains("define internal void @\"Program.Stack<int>.Push(int)\"", ir);
        Assert.Contains("define internal void @\"Program.Stack<Program.Point>.Push(Program.Point)\"", ir);
        Assert.Contains("define internal void @\"Program.Stack<Program.Name>.Push(Program.Name)\"", ir);
    }

    [Fact]
    public void GenericStructLayouts() => AssertReturns(16 + 8 + 24 + 1 + 2 + 3, """
        struct Pair<A, B>
        {
            public A First;
            public B Second;
            public Pair(A first, B second) { First = first; Second = second; }
        }

        static int Run()
        {
            var inner = new Pair<byte, long>(1, 2);
            var outer = new Pair<int, Pair<byte, long>>(3, inner);
            return sizeof(Pair<byte, long>) + sizeof(Pair<int, int>) + sizeof(Pair<int, Pair<byte, long>>)
                + outer.Second.First + (int)outer.Second.Second + outer.First;
        }
        """);

    [Fact]
    public void EachInstantiationHasItsOwnStatics()
    {
        string ir = CompileToIR("""
            static class Counter<T>
            {
                public static int Count;
                public static void Increment() => Count++;
            }

            static class Tagged<T>
            {
                public static readonly int Tag = Compute();
                static int Compute() => 7;
            }

            class Registry<T>
            {
                public static int[] Log;
                public static int Created;
                static Registry() { Log = new int[1]; Created = 100; }   // allocates, so runs at run time
                public Registry() { Created++; }
            }

            static int Run()
            {
                Counter<int>.Increment();
                Counter<int>.Increment();
                Counter<long>.Increment();
                new Registry<int>();
                new Registry<int>();
                new Registry<string>();
                return Counter<int>.Count * 10 + Counter<long>.Count + Registry<int>.Created + Registry<string>.Created + Tagged<int>.Tag;
            }
            """);
        Assert.Equal(21 + 102 + 101 + 7, LLVMTools.Interpret(ir));
        Assert.Contains("@\"Program.Registry<int>.<run cctor>\"", ir);
        Assert.Contains("@\"Program.Registry<string>.<run cctor>\"", ir);
        Assert.DoesNotContain("Program.Tagged<int>.<run cctor>", ir);
    }

    [Fact]
    public void GenericInterfacesAndBaseClasses() => AssertReturns(9 + 3 + 9 + 4 + 101, """
        interface IShape<T> { T Area(); }

        abstract class Shape<T> : IShape<T>
        {
            public abstract T Area();
            public virtual int Sides() => 0;
        }

        class Square : Shape<int>
        {
            private readonly int _side;
            public Square(int side) { _side = side; }
            public override int Area() => _side * _side;
            public override int Sides() => 4;
        }

        class Circle : Shape<long>
        {
            public override long Area() => 3;
        }

        class Wrapper<T> : IShape<T>
        {
            private readonly IShape<T> _inner;
            public Wrapper(IShape<T> inner) { _inner = inner; }
            public T Area() => _inner.Area();
        }

        static int Run()
        {
            IShape<int> square = new Square(3);
            Shape<long> circle = new Circle();
            IShape<int> wrapped = new Wrapper<int>(square);
            object o = square;
            int casts = (o is IShape<int> ? 1 : 0) + (o is IShape<long> ? 10 : 0) + (o is Shape<int> ? 100 : 0);
            return square.Area() + (int)circle.Area() + wrapped.Area() + ((Shape<int>)square).Sides() + casts;
        }
        """);

    [Fact]
    public void ConstrainedCallsOnValueTypesDontBox()
    {
        string ir = CompileToIR("""
            interface ICounter
            {
                void Increment();
                int Value { get; }
            }

            struct StructCounter : ICounter
            {
                private int _n;
                public void Increment() => _n++;
                public int Value => _n;
            }

            class ClassCounter : ICounter
            {
                private int _n;
                public void Increment() => _n += 10;
                public int Value => _n;
            }

            interface IDescribed { int Describe() => 5; }
            struct Plain : IDescribed { }

            static int Bump<T>(ref T counter) where T : ICounter
            {
                counter.Increment();
                counter.Increment();
                return counter.Value;
            }

            static int BumpCopy<T>(T counter) where T : ICounter
            {
                counter.Increment();
                return counter.Value;
            }

            // The struct only has the interface's default implementation, which needs it boxed.
            static int Describe<T>(T value) where T : IDescribed => value.Describe();

            static int Run()
            {
                var s = new StructCounter();
                var c = new ClassCounter();
                int a = Bump(ref s);        // bumps s itself
                int b = BumpCopy(s);        // bumps a copy
                int d = Bump(ref c);
                return a + b + s.Value + d + BumpCopy(c) + Describe(new Plain());
            }
            """);
        Assert.Equal(2 + 3 + 2 + 20 + 30 + 5, LLVMTools.Interpret(ir));
        Assert.Contains("call void @\"Program.StructCounter.Increment()\"", ir);
    }

    [Fact]
    public void ForeachOverAGenericCollection() => AssertReturns(6 + 5, """
        class List<T> : System.Collections.Generic.IEnumerable<T>
        {
            private readonly T[] _items = new T[4];
            private int _count;

            public void Add(T item) => _items[_count++] = item;
            public System.Collections.Generic.IEnumerator<T> GetEnumerator() => new Enumerator(this);
            System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();

            private class Enumerator : System.Collections.Generic.IEnumerator<T>
            {
                private readonly List<T> _list;
                private int _index = -1;
                public Enumerator(List<T> list) { _list = list; }
                public T Current => _list._items[_index];
                object System.Collections.IEnumerator.Current => Current;
                public bool MoveNext() => ++_index < _list._count;
                public void Reset() => _index = -1;
                public void Dispose() { }
            }
        }

        static int Sum(System.Collections.Generic.IEnumerable<int> numbers)
        {
            int sum = 0;
            foreach (int n in numbers)
                sum += n;
            return sum;
        }

        static int Run()
        {
            var numbers = new List<int>();
            numbers.Add(1);
            numbers.Add(2);
            numbers.Add(3);
            var words = new List<string>();
            words.Add("ab");
            words.Add("cde");
            int letters = 0;
            foreach (string word in words)
                letters += word.Length;
            return Sum(numbers) + letters;
        }
        """);

    [Fact]
    public void UnmanagedConstraintAndPointersToT() => AssertReturns(1 + 8 + 12 + 9, """
        struct Triple { public int A, B, C; }

        static int SizeOf<T>() where T : unmanaged => sizeof(T);
        static T Load<T>(T* pointer) where T : unmanaged => *pointer;

        static int Run()
        {
            long x = 9;
            return SizeOf<byte>() + SizeOf<long>() + SizeOf<Triple>() + (int)Load(&x);
        }
        """);

    [Fact]
    public void NewT() => AssertReturns(3 + 5 + 0 + 0 + 1, """
        class Widget { public int Size = 3; }
        struct Settings
        {
            public int Level;
            public Settings() { Level = 5; }
        }
        struct Plain { public int X; }

        static T Make<T>() where T : new() => new T();

        static int Run() => Make<Widget>().Size + Make<Settings>().Level + Make<Plain>().X + Make<int>() + 1;
        """);

    [Fact]
    public void OverloadsThatInstantiateToTheSameSignature() => AssertReturns(12, """
        class Overloads<T>
        {
            public int M(T value) => 1;
            public int M(int value) => 2;
        }

        static int CallWithT<T>(Overloads<T> overloads, T value) => overloads.M(value);

        static int Run()
        {
            var overloads = new Overloads<int>();
            return CallWithT(overloads, 0) * 10 + overloads.M(5);   // M(T), then M(int)
        }
        """);

    [Fact]
    public void EndlesslyNestingInstantiationsAreAnError()
    {
        var error = Assert.Throws<CompilationException>(() => CompileToIR("""
            class Box<T> { }
            static int Nest<T>(int depth) => depth == 0 ? 0 : Nest<Box<T>>(depth - 1);
            static int Run() => Nest<int>(3);
            """));
        Assert.Contains("nest", error.Message);
    }

    [Fact]
    public void ArchitectureChecksCompileOnlyTheSideTaken()
    {
        const string program = """
            static int Run()
            {
                if (Csos.Hardware.Arch.IsX86_64)
                    Csos.Hardware.X64.Port.Out8(0x80, 1);   // x86-64 only: may not be compiled for aarch64
                if (Csos.Hardware.Arch.IsAArch64)
                    return AArch64Only();
                return 0;
            }
            static int AArch64Only() => 64;
            """;

        string x64 = CompileToIRFor("x86_64-pc-linux-gnu", program);
        Assert.Contains("asm sideeffect \"outb $1, $0\"", x64);
        Assert.DoesNotContain("AArch64Only", x64);   // not even reached

        string arm = CompileToIRFor("aarch64-unknown-linux-gnu", program);
        Assert.DoesNotContain("outb", arm);
        Assert.Contains("AArch64Only", arm);
    }

    [Fact]
    public void IntrinsicsForAnotherArchitectureAreAnError()
    {
        var error = Assert.Throws<CompilationException>(() => CompileToIRFor("aarch64-unknown-linux-gnu", """
            static int Run()
            {
                Csos.Hardware.X64.SystemRegisters.ReadCr0();
                return 0;
            }
            """));
        Assert.Contains("X86_64 only", error.Message);
    }

    [Fact]
    public void InlineAssemblyForEachArchitecture()
    {
        const string program = """
            static int Run()
            {
                Wait();
                return 0;
            }

            [Csos.Hardware.InlineAssembly(Csos.Hardware.Architecture.X86_64, "hlt", "~{memory}")]
            [Csos.Hardware.InlineAssembly(Csos.Hardware.Architecture.AArch64, "wfi", "~{memory}")]
            static extern void Wait();
            """;

        string x64 = CompileToIRFor("x86_64-pc-linux-gnu", program);
        Assert.Contains("asm sideeffect \"hlt\"", x64);
        Assert.DoesNotContain("wfi", x64);

        string arm = CompileToIRFor("aarch64-unknown-linux-gnu", program);
        Assert.Contains("asm sideeffect \"wfi\"", arm);
        Assert.DoesNotContain("hlt", arm);

        var error = Assert.Throws<CompilationException>(() => CompileToIRFor("riscv64-unknown-linux-gnu", program));
        Assert.Contains("X86_64 and AArch64 only, compiling for RiscV64", error.Message);
    }

    [Fact]
    public void InlineAssemblyTwiceForOneArchitectureIsAnError()
    {
        var error = Assert.Throws<CompilationException>(() => CompileToIRFor("aarch64-unknown-linux-gnu", """
            static int Run()
            {
                Wait();
                return 0;
            }

            [Csos.Hardware.InlineAssembly(Csos.Hardware.Architecture.AArch64, "wfi", "~{memory}")]
            [Csos.Hardware.InlineAssembly(Csos.Hardware.Architecture.AArch64, "wfe", "~{memory}")]
            static extern void Wait();
            """));
        Assert.Contains("for AArch64 more than once", error.Message);
    }

    [Fact]
    public void InlineAssemblyMethodsAnywhere()
    {
        if (RuntimeInformation.OSArchitecture != System.Runtime.InteropServices.Architecture.X64)
            return;
        string ir = CompileToIR("""
            static int Run() => (int)AddThree(39);

            [Csos.Hardware.InlineAssembly(Csos.Hardware.Architecture.X86_64, "leaq 3($1), $0", "=r,r")]
            static extern long AddThree(long value);
            """);
        Assert.Contains("asm sideeffect \"leaq 3($1), $0\", \"=r,r\"", ir);
        Assert.Equal(42, LLVMTools.Interpret(ir));
    }

    [Fact]
    public void TargetFeaturesForEachArchitecture()
    {
        const string program = """
            static int Run() => Plain() + Constrained();

            static int Plain() => 1;

            [Csos.Hardware.TargetFeatures(Csos.Hardware.Architecture.X86_64, "-mmx,-sse,-sse2")]
            [Csos.Hardware.TargetFeatures(Csos.Hardware.Architecture.AArch64, "-neon,-fp-armv8")]
            static int Constrained() => 2;
            """;

        string x64 = CompileToIRFor("x86_64-pc-linux-gnu", program);
        Assert.Matches(@"@""Program.Constrained\(\)""\(\) [^{]*""target-features""=""-mmx,-sse,-sse2""", x64);
        Assert.DoesNotMatch(@"@""Program.Plain\(\)""\(\) [^{]*target-features", x64);
        Assert.DoesNotContain("neon", x64);

        // AArch64's always reserve x18 (for processor statics), with the method's after.
        string arm = CompileToIRFor("aarch64-unknown-linux-gnu", program);
        Assert.Matches(@"@""Program.Constrained\(\)""\(\) [^{]*""target-features""=""\+reserve-x18,-neon,-fp-armv8""", arm);
        Assert.Matches(@"@""Program.Plain\(\)""\(\) [^{]*""target-features""=""\+reserve-x18""", arm);

        Assert.DoesNotContain("target-features", CompileToIRFor("riscv64-unknown-linux-gnu", program));
    }

    [Fact]
    public void TargetFeaturesTwiceForOneArchitectureIsAnError()
    {
        var error = Assert.Throws<CompilationException>(() => CompileToIRFor("x86_64-pc-linux-gnu", """
            [Csos.Hardware.TargetFeatures(Csos.Hardware.Architecture.X86_64, "-sse")]
            [Csos.Hardware.TargetFeatures(Csos.Hardware.Architecture.X86_64, "-avx")]
            static int Run() => 1;
            """));
        Assert.Contains("[TargetFeatures] for X86_64 more than once", error.Message);
    }

    [Fact]
    public void VolatileReadsAndWrites()
    {
        string ir = CompileToIR("""
            static int Run()
            {
                int x = 5;
                System.Threading.Volatile.Write(ref x, 7);
                return System.Threading.Volatile.Read(ref x);
            }
            """);
        Assert.Contains("store atomic volatile i32 7, ptr %", ir);
        Assert.Matches(@"store atomic volatile i32 7, ptr %\S+ release, align 4", ir);
        Assert.Matches(@"load atomic volatile i32, ptr %\S+ acquire, align 4", ir);
        Assert.Equal(7, LLVMTools.Interpret(ir));
    }

    [Fact]
    public void InterlockedOperations()
    {
        string ir = CompileToIR("""
            static int Run()
            {
                int i = 5;
                long l = 1L << 40;
                object a = "a", b = "b";
                string s = "s";
                int fails = 0;
                if (System.Threading.Interlocked.CompareExchange(ref i, 7, 5) != 5 || i != 7) fails |= 1;
                if (System.Threading.Interlocked.CompareExchange(ref i, 9, 5) != 7 || i != 7) fails |= 2;
                if (System.Threading.Interlocked.Exchange(ref l, 3) != 1L << 40 || l != 3) fails |= 4;
                if (System.Threading.Interlocked.Add(ref l, 4) != 7 || System.Threading.Interlocked.Increment(ref i) != 8) fails |= 8;
                if (System.Threading.Interlocked.Decrement(ref l) != 6 || System.Threading.Interlocked.Read(ref l) != 6) fails |= 16;
                if (System.Threading.Interlocked.And(ref i, 12) != 8 || i != 8 || System.Threading.Interlocked.Or(ref i, 3) != 8 || i != 11) fails |= 32;
                if (System.Threading.Interlocked.CompareExchange(ref a, b, "x") != (object)"a" || a != (object)"a") fails |= 64;
                if (System.Threading.Interlocked.Exchange(ref s, "t") != "s" || s != "t") fails |= 128;
                uint u = 0;
                if (System.Threading.Interlocked.Decrement(ref u) != uint.MaxValue) fails |= 256;
                System.Threading.Interlocked.MemoryBarrier();
                return fails;
            }
            """);
        Assert.Contains("cmpxchg ptr %", ir);
        Assert.Matches(@"atomicrmw xchg ptr %\S+, i64 \S+ seq_cst, align 8", ir);
        Assert.Matches(@"atomicrmw add ptr %\S+, i64 \S+ seq_cst, align 8", ir);
        Assert.Contains("fence seq_cst", ir);
        Assert.Equal(0, LLVMTools.Interpret(ir));
    }

    [Fact]
    public void KernelFunctionsHaveNoRedZone()
    {
        string ir = CompileToIRFor("x86_64-unknown-none-elf", "static int Run() => 1;");
        Assert.Matches(@"define internal i32 @""Program.Run\(\)""\(\) uwtable ""no-builtins"" noredzone", ir);
    }

    [Fact]
    public void MethodImplOptionsBecomeInliningAttributes()
    {
        string ir = CompileToIR("""
            static int Run() => Never() + Always();
            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
            static int Never() => 1;
            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
            static int Always() => 2;
            """);
        Assert.Matches(@"define internal i32 @""Program.Never\(\)""\(\) uwtable ""no-builtins"" noinline \{", ir);
        Assert.Matches(@"define internal i32 @""Program.Always\(\)""\(\) uwtable ""no-builtins"" alwaysinline \{", ir);
        Assert.Equal(3, LLVMTools.Interpret(ir));
    }

    [Fact]
    public void SmallIntegerExportsAreExtendedForTheCABI()
    {
        string ir = CompileToIR("""
            static int Run() => 0;

            [UnmanagedCallersOnly(EntryPoint = "narrow")]
            static byte Narrow(sbyte a, ushort b) => (byte)(a + b);
            """);
        Assert.Contains("define zeroext i8 @narrow(i8 signext %0, i16 zeroext %1)", ir);
    }

    private static void AssertReturns(int expected, string program, params string[] references) =>
        Assert.Equal(expected, LLVMTools.Interpret(CompileToIR(program, references)));

    private static void AssertTraps(string program) => LLVMTools.InterpretExpectingTrap(CompileToIR(program));

    /// <summary>Which unwinder a test's exceptions go through.</summary>
    public enum Unwinder
    {
        /// <summary>The host's libgcc: the program runs in lli.</summary>
        Libgcc,
        /// <summary>Csos.Unwinder: the program is built into a native executable, the way the kernel is, and run.</summary>
        Csos,
        /// <summary>Csos.Unwinder, with the program built for aarch64 (and run under QEMU's user mode on a host of another architecture).</summary>
        CsosAArch64,
        /// <summary>Csos.Unwinder, with the program built for riscv64 (likewise).</summary>
        CsosRiscV64,
    }

    private static void AssertReturns(Unwinder unwinder, int expected, string program)
    {
        if (unwinder == Unwinder.Libgcc)
            AssertReturns(expected, program);
        else
            Assert.Equal(expected, RunNative(unwinder, program));
    }

    private static void AssertTraps(Unwinder unwinder, string program)
    {
        if (unwinder == Unwinder.Libgcc)
            AssertTraps(program);
        else
            Assert.True(RunNative(unwinder, program) is 132 or 133, "the program didn't trap");
    }

    /// <summary>Builds the program with Csos.Unwinder, for the host or for aarch64, and runs it.</summary>
    private static int RunNative(Unwinder unwinder, string program)
    {
        string triple = unwinder switch
        {
            Unwinder.CsosAArch64 => "aarch64-unknown-linux-gnu",
            Unwinder.CsosRiscV64 => "riscv64-unknown-linux-gnu",
            _ => HostTriple,
        };
        return LLVMTools.RunNative(CompileToIRFor(triple, program, TestAssemblies.Unwinder), triple);
    }

    /// <summary>Runs the program's Test(), which must throw an exception of the type (or one derived from it).</summary>
    private static void AssertThrows(Unwinder unwinder, string exceptionType, string program) => AssertReturns(unwinder, 42, program + $$"""

        static int Run()
        {
            try { Test(); }
            catch ({{exceptionType}}) { return 42; }
            return 1;
        }
        """);

    /// <summary>Compiles the program for the host, so lli can run it, and has LLVM verify the IR.</summary>
    private static string CompileToIR(string program, params string[] references) => CompileToIRFor(HostTriple, program, references);

    private static string CompileToIRFor(string triple, string program, params string[] references)
    {
        // Programs are an unsafe context, so they can use pointers; except async ones, since await isn't allowed in one.
        string modifiers = program.Contains("async ") ? "static" : "static unsafe";
        string source = Prelude + modifiers + " partial class Program\n{\n" + program + "\n}\n";
        string[] all = [.. references.Prepend(TestAssemblies.Runtime).Distinct()];
        using var context = new TypeSystemContext([TestAssemblies.Compile("Program", source, all), TestAssemblies.CoreLib, .. all]);
        string ir = ModuleWriter.Write(Compiler.Compile(context, Target.FromTriple(triple)));
        LLVMTools.Verify(ir);
        return ir;
    }

    private static string HostTriple => RuntimeInformation.OSArchitecture switch
    {
        System.Runtime.InteropServices.Architecture.X64 => "x86_64-pc-linux-gnu",
        System.Runtime.InteropServices.Architecture.Arm64 => "aarch64-unknown-linux-gnu",
        System.Runtime.InteropServices.Architecture.RiscV64 => "riscv64-unknown-linux-gnu",
        var other => throw new PlatformNotSupportedException($"no csosc target for a {other} host"),
    };
}
