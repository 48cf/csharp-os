using System.Runtime.CompilerServices;

namespace System;

/// <summary>
/// The root of every reference type. Its one hidden field, the pointer to the object's type, is
/// laid out by csosc rather than declared here.
/// </summary>
public class Object
{
    public Object()
    {
    }

    /// <summary>Whether the object equals this one: by default, whether it's the same object.</summary>
    public virtual bool Equals(object obj) => this == obj;

    /// <summary>
    /// A hash code for the object, equal for objects that are Equal. By default, from the
    /// object's address, which never changes: the garbage collector doesn't move objects.
    /// </summary>
    public virtual int GetHashCode() => RuntimeHelpers.GetHashCode(this);

    /// <summary>A text form of the object: by default, its type's name.</summary>
    public virtual string ToString() => RuntimeHelpers.GetTypeName(this);

    public static bool ReferenceEquals(object objA, object objB) => objA == objB;

    /// <summary>Whether both are null, or objA.Equals(objB).</summary>
    public static bool Equals(object objA, object objB)
    {
        if (objA == objB)
            return true;
        if (objA == null || objB == null)
            return false;
        return objA.Equals(objB);
    }

    /// <summary>A new object of this one's type, with a copy of its fields (shallow: references are copied, not what they refer to).</summary>
    [Intrinsic]
    protected extern object MemberwiseClone();
}

/// <summary>The base of every value type, when boxed.</summary>
public abstract unsafe class ValueType
{
    /// <summary>
    /// Whether obj is a boxed value of the same type with the same bits. (.NET compares field by
    /// field, calling Equals on each; for a struct with padding or floating-point fields, or
    /// references to objects that are Equal without being the same, implement IEquatable&lt;T&gt;.)
    /// </summary>
    public override bool Equals(object obj)
    {
        if (obj == null || RuntimeHelpers.GetMethodTable(this) != RuntimeHelpers.GetMethodTable(obj))
            return false;
        int size = RuntimeHelpers.GetBoxedValueSize(this);
        object self = this;
        byte* a = (byte*)Unsafe.As<object, nint>(ref self) + sizeof(nint);
        byte* b = (byte*)Unsafe.As<object, nint>(ref obj) + sizeof(nint);
        for (int i = 0; i < size; i++)
        {
            if (a[i] != b[i])
                return false;
        }
        return true;
    }

    /// <summary>A hash of the value's bits.</summary>
    public override int GetHashCode()
    {
        int size = RuntimeHelpers.GetBoxedValueSize(this);
        object self = this;
        byte* p = (byte*)Unsafe.As<object, nint>(ref self) + sizeof(nint);
        uint hash = 2166136261;
        for (int i = 0; i < size; i++)
            hash = (hash ^ p[i]) * 16777619;
        return (int)hash;
    }
}

/// <summary>The base of every enum type, when boxed.</summary>
public abstract unsafe class Enum : ValueType
{
    /// <summary>What csosc emits for each enum type (in its TypeInfo): its members, in declaration order.</summary>
#pragma warning disable CS0649 // csosc fills these in
    private struct EnumInfo
    {
        public uint Count;
        public ushort Size;
        public byte IsSigned;
        public byte IsFlags;
        public ulong* Values;
        public void** Names;
    }
#pragma warning restore CS0649

    /// <summary>
    /// The member's name; for a [Flags] enum, the names of the members whose bits make the value
    /// up ("Read, Write"); otherwise, or if no members make it up, the number.
    /// </summary>
    public override string ToString()
    {
        var info = (EnumInfo*)RuntimeHelpers.GetEnumInfo(this);
        ulong bits = Bits();
        for (uint i = 0; i < info->Count; i++)
        {
            if (info->Values[i] == bits)
                return Name(info, i);
        }
        if (info->IsFlags != 0 && bits != 0)
        {
            // The biggest members first, as .NET does: they're the likeliest combinations.
            string result = null;
            ulong rest = bits;
            for (uint i = info->Count; i > 0; i--)
            {
                ulong value = info->Values[i - 1];
                if (value != 0 && (rest & value) == value)
                {
                    result = result == null ? Name(info, i - 1) : Name(info, i - 1) + ", " + result;
                    rest &= ~value;
                }
            }
            if (rest == 0)
                return result;
        }
        return Number();
    }

    /// <summary>Whether all of flag's bits are set in this value (both of the same enum type).</summary>
    public bool HasFlag(Enum flag)
    {
        if (flag == null)
            throw new ArgumentNullException(nameof(flag));
        if (RuntimeHelpers.GetMethodTable(this) != RuntimeHelpers.GetMethodTable(flag))
            throw new ArgumentException("The flag isn't of the same enum type.");
        ulong bits = flag.Bits();
        return (Bits() & bits) == bits;
    }

    /// <summary>The value's bits, zero-extended.</summary>
    private ulong Bits()
    {
        var info = (EnumInfo*)RuntimeHelpers.GetEnumInfo(this);
        object self = this;
        byte* value = (byte*)Unsafe.As<object, nint>(ref self) + sizeof(nint);
        return info->Size switch
        {
            1 => *value,
            2 => *(ushort*)value,
            4 => *(uint*)value,
            _ => *(ulong*)value,
        };
    }

    private string Number()
    {
        var info = (EnumInfo*)RuntimeHelpers.GetEnumInfo(this);
        ulong bits = Bits();
        if (info->IsSigned == 0)
            return bits.ToString();
        long value = info->Size switch
        {
            1 => (sbyte)bits,
            2 => (short)bits,
            4 => (int)bits,
            _ => (long)bits,
        };
        return value.ToString();
    }

    private static string Name(EnumInfo* info, uint index)
    {
        void* name = info->Names[index];
        return Unsafe.As<nint, string>(ref *(nint*)&name);
    }
}

public struct Void
{
}
