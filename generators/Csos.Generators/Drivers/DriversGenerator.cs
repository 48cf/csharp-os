using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using Microsoft.CodeAnalysis;

namespace Csos.Generators.Drivers;

/// <summary>
/// Generates the kernel's DriverRegistry.RegisterAll: has the device tree register an instance of each
/// [Driver] class (on the architectures its attribute names, if any), in order of full name.
/// Does nothing in a compilation without the attribute.
/// </summary>
[Generator(LanguageNames.CSharp)]
public sealed class DriversGenerator : IIncrementalGenerator
{
    private const string Namespace = "Csos.Kernel.Devices";
    private const string Attribute = Namespace + ".DriverAttribute";
    private const string DriverType = Namespace + ".Driver";
    private const string ArchType = "global::Csos.Hardware.Arch";

    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        var hasAttribute = context.CompilationProvider.Select(static (compilation, _) => compilation.GetTypeByMetadataName(Attribute) != null);

        var drivers = context.SyntaxProvider.ForAttributeWithMetadataName(
                Attribute,
                static (_, _) => true,
                static (syntax, cancellationToken) => GetDriver(syntax, cancellationToken))
            .Where(static d => d != null)
            .Select(static (d, _) => d!)
            .Collect();

        context.RegisterSourceOutput(hasAttribute.Combine(drivers), static (output, input) =>
        {
            var (found, all) = input;
            if (!found)
                return;
            var valid = new List<DriverClass>();
            foreach (var driver in all)
            {
                if (driver.Problem != null)
                    output.ReportDiagnostic(Diagnostic.Create(DriverDiagnostics.InvalidDriver, driver.Location?.ToLocation(), driver.FullName, driver.Problem));
                else
                    valid.Add(driver);
            }
            output.AddSource("DriverRegistry.g.cs", Emit(valid.OrderBy(d => d.FullName, System.StringComparer.Ordinal)));
        });
    }

    private static DriverClass? GetDriver(GeneratorAttributeSyntaxContext syntax, CancellationToken cancellationToken)
    {
        if (syntax.TargetSymbol is not INamedTypeSymbol type)
            return null;
        var architectures = new List<string>();
        foreach (var attribute in syntax.Attributes)
        {
            foreach (var argument in attribute.ConstructorArguments)
            {
                var values = argument.Kind == TypedConstantKind.Array ? argument.Values : [argument];
                architectures.AddRange(values.Select(ArchitectureName).OfType<string>());
            }
        }
        string fullName = type.ToDisplayString();
        return new DriverClass(
            FullName: fullName,
            CreateTarget: "global::" + fullName,
            Problem: Problem(type, syntax.SemanticModel.Compilation.GetTypeByMetadataName(DriverType)),
            Architectures: architectures.Distinct().ToEquatableArray(),
            Location: SourceLocation.From(type.Locations.FirstOrDefault()));
    }

    /// <summary>The name of the Architecture member a [Driver] argument is.</summary>
    private static string? ArchitectureName(TypedConstant value) =>
        value.Type is INamedTypeSymbol { TypeKind: TypeKind.Enum } type
            ? type.GetMembers().OfType<IFieldSymbol>().FirstOrDefault(f => f.HasConstantValue && Equals(f.ConstantValue, value.Value))?.Name
            : null;

    /// <summary>Why the class can't be a driver the generated code creates, or null if it can.</summary>
    private static string? Problem(INamedTypeSymbol type, INamedTypeSymbol? driver)
    {
        if (type.IsAbstract)
            return "is abstract";
        if (driver == null || !DerivesFrom(type, driver))
            return $"doesn't derive from {DriverType}";
        for (var t = type; t != null; t = t.ContainingType)
        {
            if (t.IsGenericType)
                return "is generic, or in a generic type";
            if (t.DeclaredAccessibility is Accessibility.Private or Accessibility.Protected or Accessibility.ProtectedAndInternal)
                return "is private or protected, or in a type that is";
        }
        bool constructible = type.InstanceConstructors.Any(c =>
            c.Parameters.Length == 0 && c.DeclaredAccessibility is Accessibility.Public or Accessibility.Internal or Accessibility.ProtectedOrInternal);
        if (!constructible)
            return "has no public or internal parameterless constructor";
        return null;
    }

    private static bool DerivesFrom(INamedTypeSymbol type, INamedTypeSymbol baseType)
    {
        for (var t = type.BaseType; t != null; t = t.BaseType)
        {
            if (SymbolEqualityComparer.Default.Equals(t, baseType))
                return true;
        }
        return false;
    }

    private static string Emit(IEnumerable<DriverClass> drivers)
    {
        var source = new StringBuilder();
        source.AppendLine("// <auto-generated/> by Csos.Generators' DriversGenerator, from the [Driver] classes.");
        source.AppendLine();
        source.AppendLine($"namespace {Namespace};");
        source.AppendLine();
        source.AppendLine("internal static partial class DriverRegistry");
        source.AppendLine("{");
        source.AppendLine("    /// <summary>Has the device tree register each [Driver] class that's for this architecture, in order of full name.</summary>");
        source.AppendLine("    public static void RegisterAll()");
        source.AppendLine("    {");
        foreach (var driver in drivers)
        {
            string register = $"global::{Namespace}.DeviceTree.Register(new {driver.CreateTarget}());";
            if (driver.Architectures.Count == 0)
            {
                source.AppendLine($"        {register}");
            }
            else
            {
                source.AppendLine($"        if ({string.Join(" || ", driver.Architectures.Select(a => $"{ArchType}.Is{a}"))})");
                source.AppendLine($"            {register}");
            }
        }
        source.AppendLine("    }");
        source.AppendLine("}");
        return source.ToString();
    }
}

/// <summary>A [Driver] class.</summary>
/// <param name="FullName">Namespace.Type: what drivers are ordered by.</param>
/// <param name="CreateTarget">global::Namespace.Type: what the generated code creates.</param>
/// <param name="Problem">Why it can't be a driver the generated code creates (it's abstract, ...), or null.</param>
/// <param name="Architectures">The architectures it's registered on (Architecture's members' names); empty for each.</param>
internal sealed record DriverClass(
    string FullName,
    string CreateTarget,
    string? Problem,
    EquatableArray<string> Architectures,
    SourceLocation? Location);

internal static class DriverDiagnostics
{
    public static readonly DiagnosticDescriptor InvalidDriver = new(
        "CSOS0101",
        "Invalid driver",
        "Driver {0} {1}: a driver is a non-abstract, non-generic class derived from Csos.Kernel.Devices.Driver, with a parameterless constructor the generated DriverRegistry can call",
        "Csos.Drivers",
        DiagnosticSeverity.Error,
        isEnabledByDefault: true);
}
