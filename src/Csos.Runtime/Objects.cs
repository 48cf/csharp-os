namespace Csos.Runtime;

/// <summary>Creating objects, and checking their types. Compiled code calls these for newobj, box, isinst and castclass.</summary>
public static unsafe class Objects
{
    /// <summary>
    /// A new, zeroed object of the type (its header pointing to the type). Throws
    /// OutOfMemoryException when the heap is full.
    /// </summary>
    public static void* New(TypeInfo* type)
    {
        void* instance = Heap.Alloc(type->BaseSize);
        if (instance == null)
            ThrowHelpers.ThrowOutOfMemoryException();
        *(TypeInfo**)instance = type;
        return instance;
    }

    /// <summary>
    /// The object, if it's of the type or a type derived from it; null if it isn't, or is null.
    /// </summary>
    public static void* IsInstanceOf(void* instance, TypeInfo* type)
    {
        if (instance == null)
            return null;
        return IsAssignable(*(TypeInfo**)instance, type) ? instance : null;
    }

    /// <summary>
    /// Whether an object of one type can be used as the other: the same type or a base class, or
    /// for arrays, arrays whose element types are assignable reference types (covariance:
    /// a string[] is an object[]) or the same value type.
    /// </summary>
    public static bool IsAssignable(TypeInfo* from, TypeInfo* to)
    {
        if (from == to)
            return true;
        if ((to->Flags & TypeInfoFlags.IsArray) != 0)
        {
            if ((from->Flags & TypeInfoFlags.IsArray) == 0)
                return false;
            TypeInfo* fromElement = from->ElementType;
            TypeInfo* toElement = to->ElementType;
            if (fromElement == null || toElement == null
                || (fromElement->Flags & TypeInfoFlags.IsValueType) != 0 || (toElement->Flags & TypeInfoFlags.IsValueType) != 0)
                return fromElement == toElement;
            return IsAssignable(fromElement, toElement);
        }
        if ((to->Flags & TypeInfoFlags.IsInterface) != 0)
            return FindInterface(from, to) != null;
        for (TypeInfo* t = from->BaseType; t != null; t = t->BaseType)
        {
            if (t == to)
                return true;
        }
        return false;
    }

    /// <summary>
    /// The object's method for the interface's slot (the interface's slot'th method), or null
    /// if the object's type doesn't implement the interface. Compiled code calls this for calls
    /// through an interface.
    /// </summary>
    /// <remarks>TODO: a linear search on every call; cache it.</remarks>
    public static void* FindInterfaceMethod(void* instance, TypeInfo* interfaceType, int slot)
    {
        InterfaceEntry* entry = FindInterface(*(TypeInfo**)instance, interfaceType);
        return entry == null ? null : entry->Methods[slot];
    }

    private static InterfaceEntry* FindInterface(TypeInfo* type, TypeInfo* interfaceType)
    {
        for (uint i = 0; i < type->InterfaceCount; i++)
        {
            if (type->Interfaces[i].Interface == interfaceType)
                return &type->Interfaces[i];
        }
        return null;
    }
}
