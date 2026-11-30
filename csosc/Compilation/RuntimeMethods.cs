using Csosc.TypeSystem;

namespace Csosc.Compilation;

/// <summary>The exceptions compiled code checks for, each thrown by a Csos.Runtime.ThrowHelpers method.</summary>
internal enum ThrowKind
{
    NullReference,
    DivideByZero,
    /// <summary>int.MinValue / -1, and arrays of negative length.</summary>
    Overflow,
    IndexOutOfRange,
    InvalidCast,
    ArrayTypeMismatch,
}

/// <summary>
/// The Csos.Runtime methods that compiled code calls without the IL saying so, such as the
/// allocator behind newobj. They're found by name, so they're csosc's contract with the runtime.
/// </summary>
internal sealed class RuntimeMethods(TypeSystemContext context)
{
    private MethodDesc? _allocate;
    private MethodDesc? _newObject;
    private MethodDesc? _clone;
    private MethodDesc? _isInstanceOf;
    private MethodDesc? _newArray;
    private MethodDesc? _canStore;
    private MethodDesc? _findInterfaceMethod;
    private MethodDesc? _throw;
    private MethodDesc? _personality;
    private MethodDesc? _runStaticConstructor;
    private readonly Dictionary<ThrowKind, MethodDesc> _throwHelpers = [];

    /// <summary>Csos.Runtime.Heap.Alloc: raw memory.</summary>
    public MethodDesc Allocate(string neededFor) => _allocate ??= Find("Csos.Runtime", "Heap", "Alloc", neededFor);

    /// <summary>Csos.Runtime.Objects.New(TypeInfo*): a new object of a type (newobj, box).</summary>
    public MethodDesc NewObject(string neededFor) => _newObject ??= Find("Csos.Runtime", "Objects", "New", neededFor);

    /// <summary>Csos.Runtime.Objects.Clone(object): a copy of an object (Object.MemberwiseClone).</summary>
    public MethodDesc Clone(string neededFor) => _clone ??= Find("Csos.Runtime", "Objects", "Clone", neededFor);

    /// <summary>Csos.Runtime.Objects.IsInstanceOf(object, TypeInfo*): the object if it's of the type, else null (isinst, castclass, unbox).</summary>
    public MethodDesc IsInstanceOf(string neededFor) => _isInstanceOf ??= Find("Csos.Runtime", "Objects", "IsInstanceOf", neededFor);

    /// <summary>Csos.Runtime.Arrays.New(TypeInfo*, nuint): a new array (newarr).</summary>
    public MethodDesc NewArray(string neededFor) => _newArray ??= Find("Csos.Runtime", "Arrays", "New", neededFor);

    /// <summary>Csos.Runtime.Arrays.CanStore(array, object): whether an array of references can hold the object (stelem.ref).</summary>
    public MethodDesc CanStore(string neededFor) => _canStore ??= Find("Csos.Runtime", "Arrays", "CanStore", neededFor);

    /// <summary>Csos.Runtime.Objects.FindInterfaceMethod(object, TypeInfo*, int): an object's method for an interface's slot.</summary>
    public MethodDesc FindInterfaceMethod(string neededFor) => _findInterfaceMethod ??= Find("Csos.Runtime", "Objects", "FindInterfaceMethod", neededFor);

    /// <summary>Csos.Runtime.Exceptions.Throw(Exception): throws (throw, rethrow).</summary>
    public MethodDesc Throw(string neededFor) => _throw ??= Find("Csos.Runtime", "Exceptions", "Throw", neededFor);

    /// <summary>Csos.Runtime.Exceptions.Personality: the personality routine of every function with landing pads.</summary>
    public MethodDesc Personality(string neededFor) => _personality ??= Find("Csos.Runtime", "Exceptions", "Personality", neededFor);

    /// <summary>Csos.Runtime.StaticConstructors.Run(nint*, delegate*&lt;void&gt;): runs a type's static constructor once, whatever the threads.</summary>
    public MethodDesc RunStaticConstructor(string neededFor) =>
        _runStaticConstructor ??= Find("Csos.Runtime", "StaticConstructors", "Run", neededFor);

    /// <summary>Csos.Runtime.ThrowHelpers.Throw...Exception(): throws an exception compiled code checks for.</summary>
    public MethodDesc ThrowHelper(ThrowKind kind, string neededFor)
    {
        if (!_throwHelpers.TryGetValue(kind, out var helper))
            _throwHelpers[kind] = helper = Find("Csos.Runtime", "ThrowHelpers", $"Throw{kind}Exception", neededFor);
        return helper;
    }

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
