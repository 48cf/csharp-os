namespace System.Runtime.CompilerServices;

#pragma warning disable CS0626 // extern without DllImport: csosc implements these
public static unsafe class RuntimeHelpers
{
    /// <summary>The object's type, as the runtime describes it (its Csos.Runtime.TypeInfo): the pointer every object starts with.</summary>
    [Intrinsic]
    public static extern void* GetMethodTable(object obj);

    /// <summary>The name of the object's type: System.Collections.Generic.List`1[System.Int32].</summary>
    [Intrinsic]
    public static extern string GetTypeName(object obj);

    /// <summary>For a boxed enum, its type's members (csosc's EnumInfo); null for anything else.</summary>
    [Intrinsic]
    public static extern void* GetEnumInfo(object obj);

    /// <summary>For a boxed value, the size of the value (rounded up to a pointer's).</summary>
    [Intrinsic]
    public static extern int GetBoxedValueSize(object obj);

    /// <summary>
    /// Copies the data of the field (a constant array's elements, in the assembly) into the
    /// array: what C# compiles array initializers ({ 1, 2, 3 }) to.
    /// </summary>
    [Intrinsic]
    public static extern void InitializeArray(Array array, RuntimeFieldHandle fldHandle);

    /// <summary>A hash code for the object, from its address (objects don't move).</summary>
    public static int GetHashCode(object obj)
    {
        if (obj == null)
            return 0;
        ulong address = (ulong)Unsafe.As<object, nint>(ref obj);
        // Objects are 16-byte aligned; mix the rest of the bits in.
        address >>= 4;
        return (int)(address ^ (address >> 32));
    }
}
