namespace Csos.Runtime;

/// <summary>Creating arrays and checking stores into them. Compiled code calls these for newarr and stelem.ref.</summary>
public static unsafe class Arrays
{
    /// <summary>Where an array's length is: right after the header, as System.Array declares it.</summary>
    internal const int LengthOffset = 8;

    /// <summary>
    /// A new array of the type with zeroed elements. The caller checked that length isn't
    /// negative. Throws OutOfMemoryException when the heap is full.
    /// </summary>
    public static void* New(TypeInfo* type, nuint length)
    {
        // An array's length is an int; and with that, its size can't overflow.
        if (length > int.MaxValue)
            ThrowHelpers.ThrowOutOfMemoryException();
        void* array = Heap.Alloc(type->BaseSize + length * type->ComponentSize);
        if (array == null)
            ThrowHelpers.ThrowOutOfMemoryException();
        *(TypeInfo**)array = type;
        *(int*)((byte*)array + LengthOffset) = (int)length;
        return array;
    }

    /// <summary>
    /// Whether the object can be stored into the array of references: with covariance, an
    /// object[] can really be a string[], which can't hold other objects.
    /// </summary>
    public static bool CanStore(void* array, void* value)
    {
        if (value == null)
            return true;
        TypeInfo* element = (*(TypeInfo**)array)->ElementType;
        return element == null || Objects.IsAssignable(*(TypeInfo**)value, element);
    }
}
