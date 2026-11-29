using Csosc.TypeSystem;

namespace Csosc.Compilation;

/// <summary>A method native code calls into, and the symbol it's exported as.</summary>
internal sealed record ExportedMethod(string Symbol, MethodDesc Method);

/// <summary>
/// Finds the [UnmanagedCallersOnly] methods: where native code enters the program, so where
/// csosc starts looking for what to compile.
/// </summary>
internal static class UnmanagedEntryPoints
{
    public static List<ExportedMethod> Find(TypeSystemContext context)
    {
        var exports = new List<ExportedMethod>();
        var bySymbol = new Dictionary<string, MethodDesc>(StringComparer.Ordinal);
        foreach (var module in context.Modules)
        {
            foreach (var handle in module.Metadata.MethodDefinitions)
            {
                var method = module.GetMethod(handle);
                if (method.GetCustomAttribute("System.Runtime.InteropServices", "UnmanagedCallersOnlyAttribute") is not { } attribute)
                    continue;

                // C# doesn't allow it either: native code has no way to say which instantiation it calls.
                if (method.ContainsGenericParameters)
                    throw new CompilationException($"{method} is [UnmanagedCallersOnly], but generic or in a generic type");

                string? entryPoint = attribute.NamedArguments.FirstOrDefault(a => a.Name == "EntryPoint").Value as string;
                if (entryPoint == "")
                    throw new CompilationException($"{method} has an empty EntryPoint");
                string symbol = entryPoint ?? $"{method.OwningType}.{method.Name}";

                if (!bySymbol.TryAdd(symbol, method))
                {
                    throw new CompilationException(
                        $"{bySymbol[symbol]} and {method} are both exported as {symbol}; " +
                        "rename one, or give it [UnmanagedCallersOnly(EntryPoint = \"...\")]");
                }
                exports.Add(new ExportedMethod(symbol, method));
            }
        }
        return exports;
    }
}
