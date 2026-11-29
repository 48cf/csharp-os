namespace Csosc.TypeSystem;

/// <summary>
/// Vtable slots: which virtual methods share one (an override and what it overrides) and which
/// method fills a slot for a given type.
/// </summary>
internal static class VirtualMethods
{
    /// <summary>
    /// The method that introduces the vtable slot the virtual method fills: the method itself if
    /// it's newslot (virtual, abstract, new virtual), else the base class method it overrides.
    /// </summary>
    public static MethodDesc SlotDefinition(MethodDesc method)
    {
        if (!method.IsVirtual)
            throw new ArgumentException($"{method} isn't virtual", nameof(method));
        if (method.IsNewSlot)
            return method;
        for (var type = BaseClass(method.OwningType); type != null; type = BaseClass(type))
        {
            if (FindVirtual(type, method) is { } overridden)
                return SlotDefinition(overridden);
        }
        // An override of nothing: it starts its own slot.
        return method;
    }

    /// <summary>The method that fills the slot for objects of the type (null if the type doesn't derive from the slot's).</summary>
    public static MethodDesc? FindImplementation(MetadataType type, MethodDesc slot)
    {
        for (var t = type; t != null; t = BaseClass(t))
        {
            foreach (var method in t.Methods)
            {
                if (method.IsVirtual && method.Name == slot.Name && SlotDefinition(method) == slot)
                    return method;
            }
        }
        return null;
    }

    /// <summary>The type's vtable slots, by their introducing method: the base class's slots, then the type's new ones.</summary>
    public static IReadOnlyList<MethodDesc> Slots(MetadataType type)
    {
        var slots = BaseClass(type) is { } baseType ? [.. Slots(baseType)] : new List<MethodDesc>();
        foreach (var method in type.Methods)
        {
            if (method.IsVirtual && SlotDefinition(method) == method)
                slots.Add(method);
        }
        return slots;
    }

    /// <summary>An interface's slots: its instance methods (abstract, or with a default body), in declaration order.</summary>
    public static IReadOnlyList<MethodDesc> InterfaceSlots(MetadataType interfaceType) =>
        [.. interfaceType.Methods.Where(m => m.IsVirtual && !m.IsStatic)];

    /// <summary>
    /// Every interface the type implements: its own, its base classes', and their base interfaces.
    /// </summary>
    public static IReadOnlyList<MetadataType> AllInterfaces(MetadataType type)
    {
        var all = new List<MetadataType>();
        void Add(MetadataType interfaceType)
        {
            if (all.Contains(interfaceType))
                return;
            all.Add(interfaceType);
            foreach (var baseInterface in interfaceType.Interfaces)
                Add(baseInterface);
        }
        for (var t = type; t != null; t = BaseClass(t))
        {
            foreach (var interfaceType in t.Interfaces)
                Add(interfaceType);
        }
        return all;
    }

    /// <summary>
    /// The method that implements the interface method for objects of the type: an explicit
    /// implementation, else a public method with its name and signature (the most derived class
    /// first), else the interface method's own default body. Null if there's none.
    /// </summary>
    public static MethodDesc? FindInterfaceImplementation(MetadataType type, MethodDesc interfaceMethod)
    {
        for (var t = type; t != null; t = BaseClass(t))
        {
            foreach (var (body, declaration) in t.MethodImplementations)
            {
                if (declaration == interfaceMethod)
                    return body;
            }
            foreach (var method in t.Methods)
            {
                if (method.IsVirtual && !method.IsStatic && (method.Attributes & System.Reflection.MethodAttributes.MemberAccessMask) == System.Reflection.MethodAttributes.Public
                    && method.Name == interfaceMethod.Name && SameSignature(method.Signature, interfaceMethod.Signature))
                    return method;
            }
        }
        return interfaceMethod.HasBody ? interfaceMethod : null;
    }

    /// <summary>
    /// The value type's own implementation of the method, which a constrained. callvirt on a
    /// value of the type calls directly, `this` being the ref to the value; or null if its
    /// implementation is inherited (from System.ValueType or System.Object, or an interface's
    /// default), which needs the value boxed.
    /// </summary>
    public static MethodDesc? FindValueTypeImplementation(MetadataType valueType, MethodDesc method)
    {
        var implementation = !method.IsVirtual ? null
            : method.OwningType.IsInterface ? FindInterfaceImplementation(valueType, method)
            : FindImplementation(valueType, SlotDefinition(method));
        return implementation?.OwningType == valueType ? implementation : null;
    }

    /// <summary>Whether the type is the other or derives from it.</summary>
    public static bool DerivesFrom(MetadataType type, MetadataType other)
    {
        for (var t = type; t != null; t = BaseClass(t))
        {
            if (t == other)
                return true;
        }
        return false;
    }

    public static MetadataType? BaseClass(MetadataType type) => type.BaseType switch
    {
        null => null,
        MetadataType baseType => baseType,
        var other => throw new NotSupportedException($"deriving from {other}"),
    };

    /// <summary>A virtual method of the type with the method's name and signature.</summary>
    private static MethodDesc? FindVirtual(MetadataType type, MethodDesc like)
    {
        foreach (var method in type.Methods)
        {
            if (method.IsVirtual && method.Name == like.Name && SameSignature(method.Signature, like.Signature))
                return method;
        }
        return null;
    }

    private static bool SameSignature(System.Reflection.Metadata.MethodSignature<TypeDesc> a, System.Reflection.Metadata.MethodSignature<TypeDesc> b) =>
        a.GenericParameterCount == b.GenericParameterCount
        && a.ReturnType == b.ReturnType
        && a.ParameterTypes.SequenceEqual(b.ParameterTypes);
}
