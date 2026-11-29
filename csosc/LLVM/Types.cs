using System.Collections.Concurrent;
using System.Collections.Immutable;

namespace Csosc.LLVM;

/// <summary>
/// An LLVM type. ToString gives its IR spelling. Types other than named structs compare
/// structurally, so two separately built [4 x i8] are equal.
/// </summary>
internal abstract class LLVMType
{
    public static readonly VoidType Void = new();
    public static readonly LabelType Label = new();
    public static readonly IntegerType I1 = IntegerType.Get(1);
    public static readonly IntegerType I8 = IntegerType.Get(8);
    public static readonly IntegerType I16 = IntegerType.Get(16);
    public static readonly IntegerType I32 = IntegerType.Get(32);
    public static readonly IntegerType I64 = IntegerType.Get(64);
    public static readonly FloatingPointType Float = new("float", 32);
    public static readonly FloatingPointType Double = new("double", 64);
    /// <summary>An opaque pointer in address space 0.</summary>
    public static readonly PointerType Ptr = PointerType.Get(0);

    public abstract override string ToString();
}

internal sealed class VoidType : LLVMType
{
    internal VoidType() { }
    public override string ToString() => "void";
}

/// <summary>The type of a basic block, as a branch operand.</summary>
internal sealed class LabelType : LLVMType
{
    internal LabelType() { }
    public override string ToString() => "label";
}

internal sealed class IntegerType : LLVMType
{
    private static readonly ConcurrentDictionary<int, IntegerType> s_types = new();

    private IntegerType(int bits) => Bits = bits;

    public int Bits { get; }

    public static IntegerType Get(int bits) =>
        bits is >= 1 and <= (1 << 23) - 1
            ? s_types.GetOrAdd(bits, b => new IntegerType(b))
            : throw new ArgumentOutOfRangeException(nameof(bits), bits, "LLVM integers are 1 to 2^23-1 bits wide");

    public override string ToString() => "i" + Bits;
}

internal sealed class FloatingPointType : LLVMType
{
    private readonly string _name;

    internal FloatingPointType(string name, int bits)
    {
        _name = name;
        Bits = bits;
    }

    public int Bits { get; }
    public override string ToString() => _name;
}

/// <summary>An opaque pointer: LLVM pointers don't say what they point to, only their address space.</summary>
internal sealed class PointerType : LLVMType
{
    private static readonly ConcurrentDictionary<int, PointerType> s_types = new();

    private PointerType(int addressSpace) => AddressSpace = addressSpace;

    public int AddressSpace { get; }

    public static PointerType Get(int addressSpace) => s_types.GetOrAdd(addressSpace, a => new PointerType(a));

    public override string ToString() => AddressSpace == 0 ? "ptr" : $"ptr addrspace({AddressSpace})";
}

internal sealed class ArrayType(LLVMType elementType, long count) : LLVMType
{
    public LLVMType ElementType { get; } = elementType;
    public long Count { get; } = count;

    public override bool Equals(object? obj) => obj is ArrayType other && Count == other.Count && ElementType.Equals(other.ElementType);
    public override int GetHashCode() => HashCode.Combine(ElementType, Count);
    public override string ToString() => $"[{Count} x {ElementType}]";
}

/// <summary>A literal (unnamed) struct: { i32, ptr }, or &lt;{ i8, i32 }&gt; when packed.</summary>
internal sealed class StructType(ImmutableArray<LLVMType> elements, bool packed = false) : LLVMType
{
    public ImmutableArray<LLVMType> Elements { get; } = elements;
    public bool Packed { get; } = packed;

    public override bool Equals(object? obj) =>
        obj is StructType other && Packed == other.Packed && Elements.SequenceEqual(other.Elements);

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(Packed);
        foreach (var element in Elements)
            hash.Add(element);
        return hash.ToHashCode();
    }

    public override string ToString() => FormatBody(Elements, Packed);

    internal static string FormatBody(ImmutableArray<LLVMType> elements, bool packed)
    {
        string body = elements.Length == 0 ? "{}" : $"{{ {string.Join(", ", elements)} }}";
        return packed ? $"<{body}>" : body;
    }
}

/// <summary>
/// A struct with a name (%Name), which is also its identity: two named structs are different
/// types even with the same elements. Its body can be set after creation, so types can refer to
/// themselves, and may be left unset (an opaque type). Created through Module.AddNamedStruct.
/// </summary>
internal sealed class NamedStructType : LLVMType
{
    internal NamedStructType(string name) => Name = name;

    public string Name { get; }
    public ImmutableArray<LLVMType>? Elements { get; private set; }
    public bool Packed { get; private set; }
    public bool IsOpaque => Elements == null;

    public void SetBody(ImmutableArray<LLVMType> elements, bool packed = false)
    {
        if (Elements != null)
            throw new InvalidOperationException($"{this} already has a body");
        Elements = elements;
        Packed = packed;
    }

    public override string ToString() => LLVMNames.Format('%', Name);
}

internal sealed class FunctionType(LLVMType returnType, ImmutableArray<LLVMType> parameterTypes, bool isVarArg = false) : LLVMType
{
    public LLVMType ReturnType { get; } = returnType;
    public ImmutableArray<LLVMType> ParameterTypes { get; } = parameterTypes;
    public bool IsVarArg { get; } = isVarArg;

    public override bool Equals(object? obj) =>
        obj is FunctionType other && IsVarArg == other.IsVarArg && ReturnType.Equals(other.ReturnType)
        && ParameterTypes.SequenceEqual(other.ParameterTypes);

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(ReturnType);
        hash.Add(IsVarArg);
        foreach (var parameter in ParameterTypes)
            hash.Add(parameter);
        return hash.ToHashCode();
    }

    public override string ToString()
    {
        var parameters = ParameterTypes.Select(p => p.ToString());
        if (IsVarArg)
            parameters = parameters.Append("...");
        return $"{ReturnType} ({string.Join(", ", parameters)})";
    }
}
