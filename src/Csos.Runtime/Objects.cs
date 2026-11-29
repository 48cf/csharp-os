namespace Csos.Runtime;

/// <summary>Creating objects, and checking their types. Compiled code calls these for newobj, box, isinst and castclass.</summary>
public static unsafe class Objects
{
    /// <summary>
    /// A new, zeroed object of the type (its header pointing to the type), or null when the heap
    /// is full.
    /// </summary>
    public static void* New(TypeInfo* type)
    {
        void* instance = Heap.Alloc(type->BaseSize);
        if (instance != null)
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
        for (TypeInfo* t = *(TypeInfo**)instance; t != null; t = t->BaseType)
        {
            if (t == type)
                return instance;
        }
        return null;
    }
}
