using Csosc.Compilation;
using Csosc.TypeSystem;

namespace Csosc.Tests.Compilation;

public class ReachabilityScannerTests
{
    private const string Usings = "using System.Runtime.InteropServices;\n";

    [Fact]
    public void FollowsCallsAndLeavesOutTheRest()
    {
        var methods = ReachableMethods(Usings + """
            static class Program
            {
                [UnmanagedCallersOnly]
                static int Main() => A(1);

                static int A(int x) => Helper.B(x) + 1;
                static int Unused() => 5;
            }

            static class Helper
            {
                public static int B(int x) => x * 2;
                public static int AlsoUnused() => 0;
            }
            """);

        // Roslyn's generated attribute classes (EmbeddedAttribute, RefSafetyRulesAttribute) are left out too.
        Assert.Equal(["int Program.Main()", "int Program.A(int)", "int Helper.B(int)"], methods);
    }

    [Fact]
    public void ResolvesCallsIntoOtherAssembliesByExactSignature()
    {
        string library = TestAssemblies.Compile("Library", """
            public static class Library
            {
                public static int F(int x) => x;
                public static int F(long x) => 2;
            }
            """);

        var methods = ReachableMethods(Usings + """
            static class Program
            {
                [UnmanagedCallersOnly]
                static int Main() => Library.F(1);
            }
            """, library);

        Assert.Equal(["int Program.Main()", "int Library.F(int)"], methods);
    }

    [Fact]
    public void UsingAStaticFieldReachesTheStaticConstructor()
    {
        var methods = ReachableMethods(Usings + """
            static class Program
            {
                [UnmanagedCallersOnly]
                static int Main() => Config.Value;
            }

            static class Config
            {
                public static int Value = Compute();
                static int Compute() => 42;
            }
            """, TestAssemblies.Runtime);

        Assert.Equal(["int Program.Main()", "void Config..cctor()", "int Config.Compute()"],
            methods.Where(m => m.Contains("Program.") || m.Contains("Config.")));
        // What the constructor's check calls, to run it once whatever the threads.
        Assert.Contains(methods, m => m.StartsWith("void Csos.Runtime.StaticConstructors.Run("));
    }

    [Fact]
    public void ConstructingAnObjectReachesItsConstructorsAndTheAllocator()
    {
        const string program = Usings + """
            static class Program
            {
                [UnmanagedCallersOnly]
                static int Main() => new Point(3).GetX();
            }

            class Point
            {
                private int _x;
                public Point(int x) { _x = x; }
                public int GetX() => _x; // not virtual, so the callvirt C# emits for it is a plain call
            }
            """;

        using var context = Load(program, TestAssemblies.Runtime);
        var reachability = Scan(context);
        Assert.Equal(
            ["int Program.Main()", "void* Csos.Runtime.Objects.New(Csos.Runtime.TypeInfo*)", "void Point..ctor(int)", "int Point.GetX()",
             "void object..ctor()"],
            // Leaving out Csos.Runtime's memcpy and friends, exported so roots of their own, the
            // heap's insides, and the exceptions New and the callvirt to GetX can throw.
            reachability.Methods.Where(m => m.Method.OwningType.ToString() is "Program" or "Point" or "object" or "Csos.Runtime.Objects")
                .Select(m => m.Method.ToString()));
        Assert.Contains(reachability.Methods, m => m.Method.ToString() == "void* Csos.Runtime.Heap.Alloc(nuint)");
        Assert.Contains(reachability.Methods, m => m.Method.ToString() == "void Csos.Runtime.ThrowHelpers.ThrowNullReferenceException()");
        Assert.Equal(["Point"], reachability.ConstructedTypes.Where(t => t.Namespace == "").Select(t => t.ToString()));
        Assert.Contains(reachability.Fields, f => f.Name == "_x");
    }

    [Fact]
    public void AllocatingWithoutTheRuntimeIsAnError()
    {
        using var context = Load(Usings + """
            static class Program
            {
                [UnmanagedCallersOnly]
                static void Main() { new object(); }
            }
            """);

        var error = Assert.Throws<CompilationException>(() => Scan(context));
        Assert.Contains("Csos.Runtime.Objects.New", error.Message);
    }

    [Fact]
    public void ConstructingAStructDoesNotAllocate()
    {
        var methods = ReachableMethods(Usings + """
            static class Program
            {
                [UnmanagedCallersOnly]
                static int Main() => new Pair(1, 2).Sum();
            }

            struct Pair
            {
                private int _a, _b;
                public Pair(int a, int b) { _a = a; _b = b; }
                public int Sum() => _a + _b;
            }
            """);

        Assert.Equal(["int Program.Main()", "void Pair..ctor(int, int)", "int Pair.Sum()"], methods);
    }

    [Fact]
    public void VirtualCallsReachOnlyTheOverridesOfConstructedTypes()
    {
        using var context = Load(Usings + """
            static class Program
            {
                [UnmanagedCallersOnly]
                static int Main() => Make().Area();

                static Shape Make() => new Square();
            }

            abstract class Shape
            {
                public abstract int Area();
                public virtual int NeverCalled() => 0;
            }

            class Square : Shape
            {
                public override int Area() => 4;
                public override int NeverCalled() => 1;
            }

            class Circle : Shape   // never constructed
            {
                public override int Area() => 3;
            }
            """, TestAssemblies.Runtime);

        var methods = Scan(context).Methods.Select(m => m.Method.ToString()).ToList();
        Assert.Contains("int Square.Area()", methods);
        Assert.DoesNotContain("int Circle.Area()", methods);
        Assert.DoesNotContain("int Square.NeverCalled()", methods);
        Assert.DoesNotContain("int Shape.NeverCalled()", methods);
    }

    [Fact]
    public void InterfaceCallsReachOnlyTheImplementationsOfConstructedTypes()
    {
        using var context = Load(Usings + """
            static class Program
            {
                [UnmanagedCallersOnly]
                static int Main() => Make().Area();
                static IShape Make() => new Square();
            }

            interface IShape { int Area(); int NeverCalled(); }
            class Square : IShape { public int Area() => 4; public int NeverCalled() => 0; }
            class Circle : IShape { public int Area() => 3; public int NeverCalled() => 0; }   // never constructed
            """, TestAssemblies.Runtime);

        var methods = Scan(context).Methods.Select(m => m.Method.ToString()).ToList();
        Assert.Contains("int Square.Area()", methods);
        Assert.DoesNotContain("int Circle.Area()", methods);
        Assert.DoesNotContain("int Square.NeverCalled()", methods);
    }

    [Fact]
    public void EachInstantiationIsReachedOnItsOwn()
    {
        using var context = Load(Usings + """
            static class Program
            {
                [UnmanagedCallersOnly]
                static int Main() => Identity(1) + (int)Identity(2L) + new Box<int>(3).Get();

                static T Identity<T>(T value) => value;
            }

            class Box<T>
            {
                private T _value;
                public Box(T value) { _value = value; }
                public T Get() => _value;
                public void Unused() { }
            }
            """, TestAssemblies.Runtime);

        var reachability = Scan(context);
        var methods = reachability.Methods.Select(m => m.Method.ToString()).ToList();
        Assert.Contains("int Program.Identity<int>(int)", methods);
        Assert.Contains("long Program.Identity<long>(long)", methods);
        Assert.Contains("void Box<int>..ctor(int)", methods);
        Assert.Contains("int Box<int>.Get()", methods);
        Assert.DoesNotContain(methods, m => m.Contains("Unused") || m.Contains("<T>") || m.Contains('!'));
        Assert.Equal(["Box<int>"], reachability.ConstructedTypes.Where(t => t.Namespace == "").Select(t => t.ToString()));
        Assert.Contains(reachability.Fields, f => f.ToString() == "int Box<int>._value");
    }

    private static List<string> ReachableMethods(string program, params string[] references)
    {
        using var context = Load(program, references);
        return Scan(context).Methods.Select(m => m.Method.ToString()).ToList();
    }

    private static TypeSystemContext Load(string program, params string[] references) =>
        new([TestAssemblies.Compile("Program", program, references), TestAssemblies.CoreLib, .. references]);

    private static Reachability Scan(TypeSystemContext context) =>
        ReachabilityScanner.Scan(context, UnmanagedEntryPoints.Find(context).Select(e => e.Method));
}
