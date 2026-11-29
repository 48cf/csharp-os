using Csosc;
using Csosc.Compilation;
using Csosc.TypeSystem;

const string Usage = """
    usage: csosc dump <assembly.dll>...    print each assembly's types, fields, methods and IL
           csosc roots <assembly.dll>...   list the [UnmanagedCallersOnly] methods and their symbols
           csosc reachable <assembly.dll>...
                                           list the methods reachable from them, and what reached each
    """;

if (args.Length < 2)
{
    Console.Error.Write(Usage);
    return 2;
}

string[] paths = args[1..];
try
{
    switch (args[0])
    {
        case "dump":
            foreach (string path in paths)
            {
                try
                {
                    AssemblyDumper.Dump(path, Console.Out);
                }
                catch (BadImageFormatException e)
                {
                    throw new CompilationException($"{path}: {e.Message}");
                }
            }
            return 0;

        case "roots":
        {
            using var context = new TypeSystemContext(paths);
            var exports = UnmanagedEntryPoints.Find(context);
            int width = exports.Count == 0 ? 0 : exports.Max(e => e.Symbol.Length);
            foreach (var export in exports)
                Console.WriteLine($"{export.Symbol.PadRight(width)}  {export.Method}");
            return 0;
        }

        case "reachable":
        {
            using var context = new TypeSystemContext(paths);
            var exports = UnmanagedEntryPoints.Find(context);
            var reachability = ReachabilityScanner.Scan(context, exports.Select(e => e.Method));
            var symbols = exports.ToDictionary(e => e.Method, e => e.Symbol);
            var lines = reachability.Methods.Select(m => (
                Method: m.Method.ToString() + (m.Method.HasBody ? "" : " (no body)"),
                Why: m.ReachedFrom is { } from ? $"from {from.OwningType}.{from.Name}" : $"root, exported as {symbols[m.Method]}")).ToList();
            int width = lines.Count == 0 ? 0 : lines.Max(l => l.Method.Length);
            foreach (var (method, why) in lines)
                Console.WriteLine($"{method.PadRight(width)}  {why}");
            if (reachability.ConstructedTypes.Count > 0)
                Console.WriteLine($"\nconstructed types: {string.Join(", ", reachability.ConstructedTypes)}");
            return 0;
        }

        default:
            Console.Error.Write(Usage);
            return 2;
    }
}
catch (CompilationException e)
{
    Console.Error.WriteLine($"csosc: error: {e.Message}");
    return 1;
}
catch (NotSupportedException e)
{
    Console.Error.WriteLine($"csosc: not supported yet: {e.Message}");
    return 1;
}
catch (Exception e) when (e is IOException or UnauthorizedAccessException)
{
    Console.Error.WriteLine($"csosc: error: {e.Message}");
    return 1;
}
