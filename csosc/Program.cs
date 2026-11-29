using Csosc;
using Csosc.Compilation;
using Csosc.TypeSystem;

const string Usage = """
    usage: csosc dump <assembly.dll>...    print each assembly's types, fields, methods and IL
           csosc roots <assembly.dll>...   list the [UnmanagedCallersOnly] methods and their symbols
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
