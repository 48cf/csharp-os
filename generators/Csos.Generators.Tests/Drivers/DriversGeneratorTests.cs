using System.Text.RegularExpressions;
using Csos.Generators.Drivers;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Csos.Generators.Tests.Drivers;

public partial class DriversGeneratorTests
{
    // What the tests compile with besides the kernel's attribute: stand-ins for csos's
    // Architecture and Arch, Driver, and the device tree drivers are registered with.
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

        namespace Csos.Kernel.Devices
        {
            internal abstract class Driver
            {
            }

            internal static class DeviceTree
            {
                public static void Register(Driver driver) { }
            }
        }
        """;

    private const string Usings = """
        using Csos.Hardware;
        using Csos.Kernel.Devices;

        """;

    [Fact]
    public void RegistersEachDriverInOrderOfFullName()
    {
        var result = Run("""
            namespace B
            {
                [Driver] internal sealed class First : Driver { }
            }

            namespace A
            {
                internal sealed class Outer
                {
                    [Driver] internal sealed class Second : Driver { }
                }

                [Driver] internal sealed class Third : Driver { }
            }

            internal sealed class NotADriver : Driver { }
            """);
        Assert.Empty(result.Diagnostics);
        Assert.Equal(["A.Outer.Second", "A.Third", "B.First"], Registered(result.Source));
    }

    [Fact]
    public void RegistersADriverForArchitecturesOnlyOnThose()
    {
        var result = Run("""
            [Driver(Architecture.X86_64)] internal sealed class Ps2 : Driver { }
            [Driver(Architecture.AArch64, Architecture.RiscV64)] internal sealed class Gic : Driver { }
            [Driver] internal sealed class Everywhere : Driver { }
            """);
        Assert.Empty(result.Diagnostics);
        Assert.Contains("if (global::Csos.Hardware.Arch.IsX86_64)\n            global::Csos.Kernel.Devices.DeviceTree.Register(new global::Ps2());", result.Source);
        Assert.Contains("if (global::Csos.Hardware.Arch.IsAArch64 || global::Csos.Hardware.Arch.IsRiscV64)\n            global::Csos.Kernel.Devices.DeviceTree.Register(new global::Gic());", result.Source);
        Assert.Contains("\n        global::Csos.Kernel.Devices.DeviceTree.Register(new global::Everywhere());", result.Source);
    }

    [Theory]
    [InlineData("[Driver] internal abstract class D : Driver { }", "is abstract")]
    [InlineData("[Driver] internal sealed class D { }", "doesn't derive from Csos.Kernel.Devices.Driver")]
    [InlineData("[Driver] internal sealed class D<T> : Driver { }", "is generic")]
    [InlineData("internal class O { [Driver] private sealed class D : Driver { } }", "is private or protected")]
    [InlineData("[Driver] internal sealed class D : Driver { private D() { } }", "has no public or internal parameterless constructor")]
    [InlineData("[Driver] internal sealed class D(int x) : Driver { }", "has no public or internal parameterless constructor")]
    public void ReportsADriverItCantCreate(string source, string problem)
    {
        var result = Run(source);
        var diagnostic = Assert.Single(result.Diagnostics);
        Assert.Equal("CSOS0101", diagnostic.Id);
        Assert.Contains(problem, diagnostic.GetMessage(), StringComparison.Ordinal);
        Assert.Empty(Registered(result.Source));
    }

    private sealed record Result(string Source, IReadOnlyList<Diagnostic> Diagnostics);

    private static Result Run(string source)
    {
        string attribute = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Drivers", "DriverAttribute.cs"));
        var compilation = Compile([
            CSharpSyntaxTree.ParseText(attribute, path: "DriverAttribute.cs"),
            CSharpSyntaxTree.ParseText(Support, path: "Support.cs"),
            CSharpSyntaxTree.ParseText(Usings + source, path: "Drivers.cs"),
        ]);
        Assert.Empty(compilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error));

        CSharpGeneratorDriver.Create(new DriversGenerator())
            .RunGeneratorsAndUpdateCompilation(compilation, out var output, out var diagnostics);
        var errors = output.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error && d.Id != "CSOS0101").ToList();
        Assert.True(errors.Count == 0, string.Join("\n", errors));
        var generated = output.SyntaxTrees.Single(t => t.FilePath.EndsWith("DriverRegistry.g.cs", StringComparison.Ordinal));
        return new Result(generated.ToString().Replace("\r\n", "\n"), diagnostics);
    }

    private static CSharpCompilation Compile(IEnumerable<SyntaxTree> trees)
    {
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator)
            .Select(path => MetadataReference.CreateFromFile(path));
        return CSharpCompilation.Create("Drivers", trees, references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, allowUnsafe: true));
    }

    /// <summary>The drivers the source registers, in order.</summary>
    private static List<string> Registered(string source) =>
        [.. RegisterCall().Matches(source).Select(m => m.Groups[1].Value)];

    [GeneratedRegex(@"DeviceTree\.Register\(new global::([\w.]+)\(\)\);")]
    private static partial Regex RegisterCall();
}
