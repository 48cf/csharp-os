using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Emit;

namespace Csosc.Tests;

/// <summary>
/// Compiles C# test programs to IL, the way src/ is built: against Csos.CoreLib instead of the
/// .NET framework. Csos.CoreLib and Csos.Runtime are compiled from their sources in src/.
/// </summary>
internal static class TestAssemblies
{
    private static readonly string s_repoRoot = FindRepoRoot();
    private static readonly string s_outputDirectory = CreateOutputDirectory();
    private static readonly Lazy<string> s_coreLib = new(() => CompileDirectory("Csos.CoreLib"));
    private static readonly Lazy<string> s_runtime = new(() => CompileDirectory("Csos.Runtime", CoreLib));

    public static string CoreLib => s_coreLib.Value;
    public static string Runtime => s_runtime.Value;

    /// <summary>Compiles source, which can use Csos.CoreLib and the given assemblies, to a .dll; returns its path.</summary>
    public static string Compile(string assemblyName, string source, params string[] references)
    {
        // Each test's assemblies get their own directory, so tests can reuse assembly names.
        string directory = Path.Combine(s_outputDirectory, Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(directory);
        return Compile(directory, assemblyName, [CSharpSyntaxTree.ParseText(source, ParseOptions)], [CoreLib, .. references]);
    }

    private static CSharpParseOptions ParseOptions => new(LanguageVersion.Latest);

    private static string CompileDirectory(string project, params string[] references)
    {
        var trees = Directory.EnumerateFiles(Path.Combine(s_repoRoot, "src", project), "*.cs", SearchOption.AllDirectories)
            .Select(path => CSharpSyntaxTree.ParseText(File.ReadAllText(path), ParseOptions, path));
        return Compile(s_outputDirectory, project, trees, references);
    }

    private static string Compile(string directory, string assemblyName, IEnumerable<SyntaxTree> trees, IEnumerable<string> references)
    {
        var compilation = CSharpCompilation.Create(
            assemblyName,
            trees,
            references.Select(path => MetadataReference.CreateFromFile(path)),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, optimizationLevel: OptimizationLevel.Release, allowUnsafe: true));

        string path = Path.Combine(directory, assemblyName + ".dll");
        using (var output = File.Create(path))
        {
            // Without mscorlib, Roslyn can't infer the metadata version to stamp into the assembly.
            var result = compilation.Emit(output, options: new EmitOptions(runtimeMetadataVersion: "v4.0.30319"));
            var errors = result.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).ToList();
            if (errors.Count > 0)
                throw new InvalidOperationException($"compiling {assemblyName} failed:\n{string.Join("\n", errors)}");
        }
        return path;
    }

    /// <summary>build/test-assemblies/, emptied at the start of each test run.</summary>
    private static string CreateOutputDirectory()
    {
        string directory = Path.Combine(s_repoRoot, "build", "test-assemblies");
        if (Directory.Exists(directory))
            Directory.Delete(directory, recursive: true);
        Directory.CreateDirectory(directory);
        return directory;
    }

    private static string FindRepoRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory != null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "csos.slnx")))
                return directory.FullName;
        }
        throw new InvalidOperationException($"no csos.slnx above {AppContext.BaseDirectory}");
    }
}
