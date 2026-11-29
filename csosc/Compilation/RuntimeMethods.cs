using Csosc.TypeSystem;

namespace Csosc.Compilation;

/// <summary>
/// The Csos.Runtime methods that compiled code calls without the IL saying so, such as the
/// allocator behind newobj. They're found by name, so they're csosc's contract with the runtime.
/// </summary>
internal sealed class RuntimeMethods(TypeSystemContext context)
{
    private MethodDesc? _allocate;

    /// <summary>Csos.Runtime.Heap.Alloc: memory for objects, arrays and boxes.</summary>
    public MethodDesc Allocate(string neededFor) => _allocate ??= Find("Csos.Runtime", "Heap", "Alloc", neededFor);

    private MethodDesc Find(string ns, string typeName, string methodName, string neededFor)
    {
        var types = context.Modules.Select(m => m.GetType(ns, typeName)).OfType<MetadataType>().ToList();
        if (types.Count != 1)
        {
            string problem = types.Count == 0 ? "no assembly defines it" : $"{string.Join(" and ", types.Select(t => t.Module))} all define it";
            throw new CompilationException($"{neededFor} needs the runtime's {ns}.{typeName}.{methodName}, but {problem}");
        }
        return types[0].Methods.SingleOrDefault(m => m.Name == methodName && m.IsStatic)
            ?? throw new CompilationException($"{neededFor} needs the runtime's {ns}.{typeName}.{methodName}, but {types[0].Module} doesn't define that method");
    }
}
