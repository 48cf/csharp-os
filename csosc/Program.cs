using Csosc;
using Csosc.CodeGen;
using Csosc.Compilation;
using Csosc.LLVM;
using Csosc.TypeSystem;

const string Usage = """
    usage: csosc compile [--target <triple>] -o <output.ll> <assembly.dll>...
                                           compile to LLVM IR (the target defaults to x86_64-unknown-none-elf)
           csosc dump <assembly.dll>...    print each assembly's types, fields, methods and IL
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
        case "compile":
        {
            string? output = null;
            string triple = "x86_64-unknown-none-elf";
            var inputs = new List<string>();
            for (int i = 1; i < args.Length; i++)
            {
                switch (args[i])
                {
                    case "-o" when i + 1 < args.Length: output = args[++i]; break;
                    case "--target" when i + 1 < args.Length: triple = args[++i]; break;
                    case var option when option.StartsWith('-'):
                        Console.Error.Write(Usage);
                        return 2;
                    default: inputs.Add(args[i]); break;
                }
            }
            if (output == null || inputs.Count == 0)
            {
                Console.Error.Write(Usage);
                return 2;
            }

            using var context = new TypeSystemContext(inputs);
            var module = Compiler.Compile(context, Target.FromTriple(triple));
            module.SourceFileName = Path.GetFileName(inputs[0]);
            using (var writer = new StreamWriter(output))
                ModuleWriter.Write(module, writer);
            return 0;
        }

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
            var (exports, reachability, _, preinitializer) = Compiler.Analyze(context, Target.FromTriple("x86_64-unknown-none-elf"));
            var symbols = exports.ToDictionary(e => e.Method, e => e.Symbol);
            var lines = reachability.Methods.Select(m => (
                Method: m.Method.ToString() + (m.Method.HasBody ? "" : " (no body)"),
                Why: m.ReachedFrom is { } from
                    ? $"from {from.OwningType}.{from.Name}{(from.Instantiation.IsEmpty ? "" : $"<{string.Join(", ", from.Instantiation)}>")}"
                    : $"root, exported as {symbols[m.Method]}")).ToList();
            int width = lines.Count == 0 ? 0 : lines.Max(l => l.Method.Length);
            foreach (var (method, why) in lines)
                Console.WriteLine($"{method.PadRight(width)}  {why}");
            if (reachability.ConstructedTypes.Count > 0)
                Console.WriteLine($"\nconstructed types: {string.Join(", ", reachability.ConstructedTypes)}");
            var withConstructors = reachability.StaticsUsed.Where(t => t.StaticConstructor != null).ToList();
            var atCompileTime = withConstructors.Where(preinitializer.IsPreinitialized).ToList();
            if (atCompileTime.Count > 0)
                Console.WriteLine($"\nstatic constructors run at compile time: {string.Join(", ", atCompileTime)}");
            foreach (var type in withConstructors.Except(atCompileTime))
                Console.WriteLine($"static constructor of {type} runs at run time: {preinitializer.GetFailure(type)}");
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
