using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Text;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Csos.Generators.Startup;

/// <summary>
/// Generates the kernel's StartupGraph.Run: its startup tasks ([StartupTask] methods), in the
/// order the stages they require and provide (Requires&lt;T&gt;, Provides&lt;T&gt;) put them in,
/// worked out for each architecture. Does nothing in a compilation without the attributes.
/// </summary>
[Generator(LanguageNames.CSharp)]
public sealed class StartupGraphGenerator : IIncrementalGenerator
{
    private const string Namespace = "Csos.Kernel.Startup";
    private const string TaskAttribute = "StartupTaskAttribute";
    private const string RequiresAttribute = "RequiresAttribute`1";
    private const string ProvidesAttribute = "ProvidesAttribute`1";
    private const string ArchitectureType = "Csos.Hardware.Architecture";
    private const string ArchType = "global::Csos.Hardware.Arch";

    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        var startupContext = context.CompilationProvider.Select((compilation, _) =>
        {
            bool hasAttributes = compilation.GetTypeByMetadataName($"{Namespace}.{TaskAttribute}") != null;
            var architectures = compilation.GetTypeByMetadataName(ArchitectureType) is { TypeKind: TypeKind.Enum } architecture
                ? architecture.GetMembers().OfType<IFieldSymbol>().Where(f => f.HasConstantValue).Select(f => f.Name).ToEquatableArray()
                : default;
            return new StartupContext(hasAttributes, architectures);
        });

        var methods = context.SyntaxProvider.CreateSyntaxProvider(
                static (node, _) => node is MethodDeclarationSyntax { AttributeLists.Count: > 0 },
                static (syntax, cancellationToken) => GetStartupMethod(syntax, cancellationToken))
            .Where(static m => m != null)
            .Select(static (m, _) => m!)
            .Collect();

        context.RegisterSourceOutput(startupContext.Combine(methods), static (output, input) =>
        {
            var (startup, found) = input;
            if (!startup.HasAttributes)
                return;
            var ordering = StartupOrdering.Build(found, startup.Architectures);
            foreach (var diagnostic in ordering.Diagnostics)
                output.ReportDiagnostic(diagnostic);
            output.AddSource("StartupGraph.g.cs", Emit(ordering));
        });
    }

    /// <summary>The method, if it has startup attributes.</summary>
    private static StartupMethod? GetStartupMethod(GeneratorSyntaxContext syntax, CancellationToken cancellationToken)
    {
        if (syntax.SemanticModel.GetDeclaredSymbol(syntax.Node, cancellationToken) is not IMethodSymbol method)
            return null;

        bool isTask = false;
        var architectures = new List<string>();
        var requires = new List<StageReference>();
        var provides = new List<StageReference>();
        foreach (var attribute in method.GetAttributes())
        {
            if (attribute.AttributeClass is not { } type || type.ContainingNamespace?.ToDisplayString() != Namespace)
                continue;
            var location = SourceLocation.From(attribute.ApplicationSyntaxReference?.GetSyntax(cancellationToken).GetLocation());
            switch (type.MetadataName)
            {
                case TaskAttribute:
                    isTask = true;
                    foreach (var argument in attribute.ConstructorArguments)
                    {
                        var values = argument.Kind == TypedConstantKind.Array ? argument.Values : [argument];
                        architectures.AddRange(values.Select(v => ArchitectureName(v)).OfType<string>());
                    }
                    break;
                case RequiresAttribute when Stage(type, location) is { } stage:
                    requires.Add(stage);
                    break;
                case ProvidesAttribute when Stage(type, location) is { } stage:
                    provides.Add(stage);
                    break;
            }
        }
        if (!isTask && requires.Count == 0 && provides.Count == 0)
            return null;

        var containingTypes = new List<INamedTypeSymbol>();
        for (var type = method.ContainingType; type != null; type = type.ContainingType)
            containingTypes.Insert(0, type);
        string typeName = string.Join(".", containingTypes.Select(t => t.Name));
        string ns = method.ContainingNamespace is { IsGlobalNamespace: false } n ? n.ToDisplayString() + "." : "";
        return new StartupMethod(
            FullName: $"{ns}{typeName}.{method.Name}",
            Name: $"{typeName}.{method.Name}",
            CallTarget: $"global::{ns}{typeName}.{method.Name}",
            IsTask: isTask,
            Problem: Problem(method, containingTypes),
            Architectures: architectures.Distinct().ToEquatableArray(),
            Requires: requires.ToEquatableArray(),
            Provides: provides.ToEquatableArray(),
            Location: SourceLocation.From(method.Locations.FirstOrDefault()));
    }

    private static StageReference? Stage(INamedTypeSymbol attribute, SourceLocation? location) =>
        attribute.TypeArguments is [INamedTypeSymbol { TypeKind: not TypeKind.Error } stage]
            ? new StageReference(stage.ToDisplayString(), stage.Name, location)
            : null;

    /// <summary>The name of the Architecture member a [StartupTask] argument is.</summary>
    private static string? ArchitectureName(TypedConstant value) =>
        value.Type is INamedTypeSymbol { TypeKind: TypeKind.Enum } type
            ? type.GetMembers().OfType<IFieldSymbol>().FirstOrDefault(f => f.HasConstantValue && Equals(f.ConstantValue, value.Value))?.Name
            : null;

    /// <summary>Why the method can't be a startup task, or null if it can.</summary>
    private static string? Problem(IMethodSymbol method, List<INamedTypeSymbol> containingTypes)
    {
        if (!method.IsStatic)
            return "isn't static";
        if (!method.ReturnsVoid)
            return "doesn't return void";
        if (method.Parameters.Length > 0)
            return "has parameters";
        if (method.IsGenericMethod)
            return "is generic";
        if (method.IsAsync)
            return "is async";
        if (containingTypes.Any(t => t.IsGenericType))
            return "is in a generic type";
        if (IsHidden(method.DeclaredAccessibility))
            return "is private or protected";
        if (containingTypes.Any(t => IsHidden(t.DeclaredAccessibility)))
            return "is in a private or protected type";
        return null;
    }

    private static bool IsHidden(Accessibility accessibility) =>
        accessibility is Accessibility.Private or Accessibility.Protected or Accessibility.ProtectedAndInternal;

    private static string Emit(StartupOrdering ordering)
    {
        var source = new StringBuilder();
        source.AppendLine("// <auto-generated/> by Csos.Generators' StartupGraphGenerator, from the [StartupTask] methods.");
        source.AppendLine();
        source.AppendLine($"namespace {Namespace};");
        source.AppendLine();
        source.AppendLine("internal static unsafe partial class StartupGraph");
        source.AppendLine("{");
        source.AppendLine("    /// <summary>Runs each startup task, after the tasks that provide the stages it requires.</summary>");
        source.AppendLine("    public static void Run()");
        source.AppendLine("    {");

        var orders = ordering.Orders;
        if (orders.Select(o => o.Tasks).Distinct(TaskListComparer.Instance).Count() <= 1)
        {
            // The same everywhere: one list.
            EmitTasks(source, orders.IsEmpty ? [] : orders[0].Tasks, "        ");
        }
        else
        {
            for (int i = 0; i < orders.Length; i++)
            {
                source.AppendLine($"        {(i == 0 ? "if" : "else if")} ({ArchType}.Is{orders[i].Architecture})");
                source.AppendLine("        {");
                EmitTasks(source, orders[i].Tasks, "            ");
                source.AppendLine("        }");
            }
        }

        source.AppendLine("    }");
        source.AppendLine("}");
        return source.ToString();
    }

    private static void EmitTasks(StringBuilder source, ImmutableArray<StartupMethod> tasks, string indent)
    {
        foreach (var task in tasks)
            source.AppendLine($"{indent}RunTask(\"{task.Name}\", &{task.CallTarget});");
    }

    private sealed class TaskListComparer : IEqualityComparer<ImmutableArray<StartupMethod>>
    {
        public static readonly TaskListComparer Instance = new();

        public bool Equals(ImmutableArray<StartupMethod> x, ImmutableArray<StartupMethod> y) => x.SequenceEqual(y);

        public int GetHashCode(ImmutableArray<StartupMethod> obj) => obj.Length;
    }
}
