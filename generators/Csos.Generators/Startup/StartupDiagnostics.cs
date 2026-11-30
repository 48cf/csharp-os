using Microsoft.CodeAnalysis;

namespace Csos.Generators.Startup;

internal static class StartupDiagnostics
{
    private const string Category = "Csos.Startup";

    public static readonly DiagnosticDescriptor InvalidTask = new(
        "CSOS0001",
        "Invalid startup task",
        "Startup task {0} {1}: a startup task is a static, parameterless, non-generic method returning void, which the generated StartupGraph can call",
        Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    public static readonly DiagnosticDescriptor Cycle = new(
        "CSOS0002",
        "Startup tasks form a cycle",
        "Startup tasks form a cycle{0}: {1}",
        Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    public static readonly DiagnosticDescriptor MissingStage = new(
        "CSOS0003",
        "Required stage isn't provided",
        "Startup task {0} requires {1}, which no startup task provides{2}",
        Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    public static readonly DiagnosticDescriptor NotATask = new(
        "CSOS0004",
        "Requires or Provides on a method that isn't a startup task",
        "{0} requires or provides stages, but isn't a [StartupTask]",
        Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true);
}
