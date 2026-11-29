using System.Runtime.InteropServices;

namespace Csos.Runtime;

/// <summary>
/// What every object points to first: its type's description. csosc emits one, as a constant
/// global, for each type whose objects can exist or that code casts to; this struct is its
/// layout, which csosc and the runtime agree on.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public unsafe struct TypeInfo
{
    /// <summary>The base class's TypeInfo; null for System.Object.</summary>
    public TypeInfo* BaseType;

    /// <summary>The size of an instance in bytes, header included. For strings and arrays, the size before the elements.</summary>
    public uint BaseSize;

    /// <summary>For strings and arrays, the size of an element; otherwise 0.</summary>
    public ushort ComponentSize;

    public TypeInfoFlags Flags;

    /// <summary>The number of entries in the vtable that follows this struct.</summary>
    public uint VTableLength;

    private uint _reserved;

    /// <summary>For an array type, its element type's TypeInfo (a value type's boxed one); null for arrays of pointers and other types.</summary>
    public TypeInfo* ElementType;

    // The vtable follows: VTableLength function pointers, one per virtual method slot. A slot
    // whose method is never called virtually is null.

    /// <summary>The vtable's first entry.</summary>
    public void** VTable
    {
        get
        {
            fixed (TypeInfo* self = &this)
                return (void**)(self + 1);
        }
    }
}

public enum TypeInfoFlags : ushort
{
    None = 0,
    /// <summary>A boxed value type: the value follows the header.</summary>
    IsValueType = 1,
    /// <summary>An array type: its length, then its elements, follow the header.</summary>
    IsArray = 2,
}
