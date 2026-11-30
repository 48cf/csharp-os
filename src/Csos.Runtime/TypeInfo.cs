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

    /// <summary>The number of entries in Interfaces.</summary>
    public uint InterfaceCount;

    /// <summary>For an array type, its element type's TypeInfo (a value type's boxed one); null for arrays of pointers and other types.</summary>
    public TypeInfo* ElementType;

    /// <summary>
    /// The interfaces the type implements (all of them: its base classes' and base interfaces'
    /// too), each with the type's methods for it.
    /// </summary>
    public InterfaceEntry* Interfaces;

    /// <summary>Where the type's objects hold references, for the garbage collector; null if they hold none.</summary>
    public GCInfo* GCInfo;

    /// <summary>The type's name, as a System.String (System.Collections.Generic.List`1[System.Int32]).</summary>
    public void* Name;

    /// <summary>For an enum, its members' values and names (System.Enum reads them); null for any other type.</summary>
    public void* EnumInfo;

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
    /// <summary>An interface: only ever a cast target or an interface map's key, never an object's type.</summary>
    IsInterface = 4,
}

/// <summary>An interface a type implements, and the type's methods for it, in the order the interface declares them.</summary>
[StructLayout(LayoutKind.Sequential)]
public unsafe struct InterfaceEntry
{
    public TypeInfo* Interface;
    public void** Methods;
}

/// <summary>
/// Where a type's objects hold references to other objects: ReferenceCount offsets in the
/// object (from its start, the header's), then ElementReferenceCount offsets in each of an
/// array's elements (from the element's start). Each offset is a uint, following this struct.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public unsafe struct GCInfo
{
    public uint ReferenceCount;
    public uint ElementReferenceCount;

    /// <summary>The offsets: ReferenceCount in the object, then ElementReferenceCount in each element.</summary>
    public uint* Offsets
    {
        get
        {
            fixed (GCInfo* self = &this)
                return (uint*)(self + 1);
        }
    }
}
