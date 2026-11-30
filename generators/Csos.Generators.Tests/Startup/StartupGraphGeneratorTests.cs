using System.Text.RegularExpressions;
using Csos.Generators.Startup;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Csos.Generators.Tests.Startup;

public partial class StartupGraphGeneratorTests
{
    // What the tests compile with besides the kernel's attributes: stand-ins for csos's
    // Architecture and Arch, and the hand-written half of StartupGraph.
    private const string Support = """
        namespace Csos.Hardware
        {
            public enum Architecture { X86_64, AArch64, RiscV64 }

            public static class Arch
            {
                public static bool IsX86_64 => true;
                public static bool IsAArch64 => false;
                public static bool IsRiscV64 => false;
            }
        }

        namespace Csos.Kernel.Startup
        {
            internal static unsafe partial class StartupGraph
            {
                private static void RunTask(string name, delegate*<void> task) => task();
            }
        }
        """;

    private const string Usings = """
        using Csos.Hardware;
        using Csos.Kernel.Startup;

        """;

    [Fact]
    public void OrdersTasksAfterTheStagesTheyRequire()
    {
        var result = Run("""
            internal abstract class HeapReady : StartupStage;

            internal static class A
            {
                [StartupTask, Requires<HeapReady>]
                internal static void UseHeap() { }
            }

            internal static class Z
            {
                [StartupTask, Provides<HeapReady>]
                internal static void StartHeap() { }
            }
            """);
        Assert.Empty(result.Diagnostics);
        Assert.Equal(["Z.StartHeap", "A.UseHeap"], Tasks(result.Source));
    }

    [Fact]
    public void OrdersUnrelatedTasksByFullName()
    {
        var result = Run("""
            namespace B
            {
                internal static class First
                {
                    [StartupTask] internal static void Run() { }
                }
            }

            namespace A
            {
                internal static class Second
                {
                    [StartupTask] internal static void Run() { }
                }
            }
            """);
        Assert.Empty(result.Diagnostics);
        Assert.Equal(["Second.Run", "First.Run"], Tasks(result.Source));
    }

    [Fact]
    public void ReachesAStageOnlyOnceEachOfItsProvidersHasRun()
    {
        var result = Run("""
            internal abstract class DevicesReady : StartupStage;
            internal abstract class MemoryReady : StartupStage;

            internal static class Tasks
            {
                [StartupTask, Requires<DevicesReady>]
                internal static void A() { }

                [StartupTask, Provides<DevicesReady>]
                internal static void B() { }

                [StartupTask, Requires<MemoryReady>, Provides<DevicesReady>]
                internal static void C() { }

                [StartupTask, Provides<MemoryReady>]
                internal static void D() { }
            }
            """);
        Assert.Empty(result.Diagnostics);
        Assert.Equal(["Tasks.B", "Tasks.D", "Tasks.C", "Tasks.A"], Tasks(result.Source));
    }

    [Fact]
    public void OrdersEachArchitecturesTasksSeparately()
    {
        var result = Run("""
            internal abstract class InterruptsReady : StartupStage;

            internal static class Tasks
            {
                [StartupTask(Architecture.X86_64), Provides<InterruptsReady>]
                internal static void StartApics() { }

                [StartupTask(Architecture.AArch64, Architecture.RiscV64), Provides<InterruptsReady>]
                internal static void StartFromDeviceTree() { }

                [StartupTask, Requires<InterruptsReady>]
                internal static void EnableInterrupts() { }
            }
            """);
        Assert.Empty(result.Diagnostics);
        var branches = Branches(result.Source);
        Assert.Equal(["X86_64", "AArch64", "RiscV64"], branches.Keys);
        Assert.Equal(["Tasks.StartApics", "Tasks.EnableInterrupts"], branches["X86_64"]);
        Assert.Equal(["Tasks.StartFromDeviceTree", "Tasks.EnableInterrupts"], branches["AArch64"]);
        Assert.Equal(["Tasks.StartFromDeviceTree", "Tasks.EnableInterrupts"], branches["RiscV64"]);
    }

    [Fact]
    public void WritesOneListWhenEveryArchitectureHasTheSameTasks()
    {
        var result = Run("""
            internal static class Tasks
            {
                [StartupTask] internal static void A() { }
            }
            """);
        Assert.Empty(Branches(result.Source));
        Assert.Equal(["Tasks.A"], Tasks(result.Source));
    }

    [Fact]
    public void ReportsACycle()
    {
        var result = Run("""
            internal abstract class S1 : StartupStage;
            internal abstract class S2 : StartupStage;

            internal static class Tasks
            {
                [StartupTask] internal static void Unrelated() { }

                [StartupTask, Requires<S2>, Provides<S1>]
                internal static void B() { }

                [StartupTask, Requires<S1>, Provides<S2>]
                internal static void A() { }
            }
            """);
        var diagnostic = Assert.Single(result.Diagnostics);
        Assert.Equal("CSOS0002", diagnostic.Id);
        Assert.Equal("Startup tasks form a cycle: Tasks.A → (S2) → Tasks.B → (S1) → Tasks.A", diagnostic.GetMessage());
    }

    [Fact]
    public void ReportsATaskThatRequiresItsOwnStage()
    {
        var result = Run("""
            internal abstract class S : StartupStage;

            internal static class Tasks
            {
                [StartupTask, Requires<S>, Provides<S>]
                internal static void A() { }
            }
            """);
        var diagnostic = Assert.Single(result.Diagnostics);
        Assert.Equal("CSOS0002", diagnostic.Id);
        Assert.Equal("Startup tasks form a cycle: Tasks.A → (S) → Tasks.A", diagnostic.GetMessage());
    }

    [Fact]
    public void ReportsAStageNothingProvidesOnTheArchitecturesItsMissingOn()
    {
        const string source = """
            internal abstract class AcpiReady : StartupStage;

            internal static class Tasks
            {
                [StartupTask(Architecture.X86_64), Provides<AcpiReady>]
                internal static void LoadAcpi() { }

                [StartupTask, Requires<AcpiReady>]
                internal static void UseAcpi() { }
            }
            """;
        var result = Run(source);
        var diagnostic = Assert.Single(result.Diagnostics);
        Assert.Equal("CSOS0003", diagnostic.Id);
        Assert.Equal("Startup task Tasks.UseAcpi requires AcpiReady, which no startup task provides on AArch64 and RiscV64", diagnostic.GetMessage());
        Assert.Equal("Tasks.cs", diagnostic.Location.GetLineSpan().Path);
        Assert.StartsWith("Requires<AcpiReady>", (Usings + source)[diagnostic.Location.SourceSpan.Start..], StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("internal void Task() { }", "isn't static")]
    [InlineData("internal static int Task() => 0;", "doesn't return void")]
    [InlineData("internal static void Task(int x) { }", "has parameters")]
    [InlineData("internal static void Task<T>() { }", "is generic")]
    [InlineData("private static void Task() { }", "is private or protected")]
    public void ReportsAMethodThatCantBeATask(string method, string problem)
    {
        var result = Run($$"""
            internal class Tasks
            {
                [StartupTask] {{method}}
            }
            """);
        var diagnostic = Assert.Single(result.Diagnostics);
        Assert.Equal("CSOS0001", diagnostic.Id);
        Assert.StartsWith($"Startup task Tasks.Task {problem}:", diagnostic.GetMessage());
    }

    [Fact]
    public void ReportsATaskInAPrivateType()
    {
        var result = Run("""
            internal static class Outer
            {
                private static class Inner
                {
                    [StartupTask] internal static void Task() { }
                }
            }
            """);
        var diagnostic = Assert.Single(result.Diagnostics);
        Assert.Equal("CSOS0001", diagnostic.Id);
        Assert.StartsWith("Startup task Outer.Inner.Task is in a private or protected type:", diagnostic.GetMessage());
    }

    [Fact]
    public void ReportsRequiresOnAMethodThatIsntATask()
    {
        var result = Run("""
            internal abstract class S : StartupStage;

            internal static class Tasks
            {
                [StartupTask, Provides<S>] internal static void A() { }

                [Requires<S>] internal static void B() { }
            }
            """);
        var diagnostic = Assert.Single(result.Diagnostics);
        Assert.Equal("CSOS0004", diagnostic.Id);
        Assert.Equal("Tasks.B requires or provides stages, but isn't a [StartupTask]", diagnostic.GetMessage());
    }

    [Fact]
    public void GeneratesNothingWithoutTheAttributes()
    {
        var compilation = Compile([CSharpSyntaxTree.ParseText("internal static class C { }")]);
        var driver = CSharpGeneratorDriver.Create(new StartupGraphGenerator()).RunGenerators(compilation);
        Assert.Empty(driver.GetRunResult().GeneratedTrees);
    }

    private sealed record Result(string Source, IReadOnlyList<Diagnostic> Diagnostics);

    /// <summary>
    /// Compiles the source, with the kernel's attributes, through the generator: what it
    /// generated and reported. What it generated has to compile.
    /// </summary>
    private static Result Run(string source)
    {
        string attributes = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Startup", "StartupAttributes.cs"));
        var compilation = Compile([
            CSharpSyntaxTree.ParseText(attributes, path: "StartupAttributes.cs"),
            CSharpSyntaxTree.ParseText(Support, path: "Support.cs"),
            CSharpSyntaxTree.ParseText(Usings + source, path: "Tasks.cs"),
        ]);
        Assert.Empty(compilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error));

        CSharpGeneratorDriver.Create(new StartupGraphGenerator())
            .RunGeneratorsAndUpdateCompilation(compilation, out var output, out var diagnostics);
        var errors = output.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ToList();
        Assert.True(errors.Count == 0, string.Join("\n", errors));
        var generated = output.SyntaxTrees.Single(t => t.FilePath.EndsWith("StartupGraph.g.cs", StringComparison.Ordinal));
        return new Result(generated.ToString(), diagnostics);
    }

    private static CSharpCompilation Compile(IEnumerable<SyntaxTree> trees)
    {
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator)
            .Select(path => MetadataReference.CreateFromFile(path));
        return CSharpCompilation.Create("Tasks", trees, references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, allowUnsafe: true));
    }

    /// <summary>The tasks the source runs, in order.</summary>
    private static List<string> Tasks(string source) =>
        [.. RunTaskCall().Matches(source).Select(m => m.Groups[1].Value)];

    /// <summary>For each architecture with a branch of its own, the tasks it runs, in order.</summary>
    private static Dictionary<string, List<string>> Branches(string source)
    {
        var branches = new Dictionary<string, List<string>>();
        var starts = ArchBranch().Matches(source);
        for (int i = 0; i < starts.Count; i++)
        {
            int end = i + 1 < starts.Count ? starts[i + 1].Index : source.Length;
            branches[starts[i].Groups[1].Value] = Tasks(source[starts[i].Index..end]);
        }
        return branches;
    }

    [GeneratedRegex("""RunTask\("([^"]*)", """)]
    private static partial Regex RunTaskCall();

    [GeneratedRegex("""if \(global::Csos\.Hardware\.Arch\.Is(\w+)\)""")]
    private static partial Regex ArchBranch();
}
