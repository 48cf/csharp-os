using System.Collections.Immutable;
using System.Numerics;

namespace Csosc.LLVM;

/// <summary>Anything an instruction can take as an operand: constants, globals, arguments, instructions, blocks.</summary>
internal abstract class Value(LLVMType type)
{
    public LLVMType Type { get; } = type;
}

/// <summary>
/// A function-local value (argument, instruction result or block). Name is a hint: ModuleWriter
/// makes names unique within the function, and numbers the unnamed ones (%0, %1, ...).
/// </summary>
internal abstract class LocalValue(LLVMType type) : Value(type)
{
    public string? Name { get; set; }
}

internal sealed class Argument(Function parent, int index, LLVMType type) : LocalValue(type)
{
    public Function Parent { get; } = parent;
    public int Index { get; } = index;
    /// <summary>Parameter attributes, in IR spelling: noalias, nonnull, zeroext, ...</summary>
    public List<string> Attributes { get; } = [];
}

/// <summary>A constant. ModuleWriter spells each kind; globals are constants too (their address).</summary>
internal abstract class Constant(LLVMType type) : Value(type);

internal sealed class ConstantInt : Constant
{
    private ConstantInt(IntegerType type, BigInteger value) : base(type) => Value = value;

    /// <summary>The value, sign-extended from the type's width (i8 255 is -1); i1 true is -1 too.</summary>
    public BigInteger Value { get; }

    public static ConstantInt Get(IntegerType type, BigInteger value)
    {
        // Wrap to the type's width and sign-extend, so every bit pattern has one representation.
        var modulus = BigInteger.One << type.Bits;
        var wrapped = ((value % modulus) + modulus) % modulus;
        if (wrapped >= modulus >> 1)
            wrapped -= modulus;
        return new ConstantInt(type, wrapped);
    }

    public static ConstantInt Get(IntegerType type, long value) => Get(type, (BigInteger)value);
    public static ConstantInt Bool(bool value) => Get(LLVMType.I1, value ? 1 : 0);
}

internal sealed class ConstantFloat : Constant
{
    public ConstantFloat(FloatingPointType type, double value) : base(type)
    {
        if (type.Bits == 32 && !double.IsNaN(value) && (double)(float)value != value)
            throw new ArgumentException($"{value} isn't exactly representable as a float", nameof(value));
        Value = value;
    }

    public double Value { get; }
}

/// <summary>null, of a pointer type.</summary>
internal sealed class ConstantNull(PointerType type) : Constant(type);

/// <summary>inttoptr (iN value to ptr): a constant address, such as a memory-mapped device's.</summary>
internal sealed class ConstantIntToPtr(ConstantInt value, PointerType type) : Constant(type)
{
    public ConstantInt Value { get; } = value;
}

/// <summary>getelementptr (i8, ptr base, iN offset): a constant address offset bytes past another, such as a field of a global.</summary>
internal sealed class ConstantByteOffset(Constant pointer, ConstantInt offset) : Constant(LLVMType.Ptr)
{
    public Constant Pointer { get; } = pointer;
    public ConstantInt Offset { get; } = offset;
}

/// <summary>zeroinitializer: all zero bits, of any type.</summary>
internal sealed class ConstantZero(LLVMType type) : Constant(type);

internal sealed class Undef(LLVMType type) : Constant(type);

internal sealed class Poison(LLVMType type) : Constant(type);

/// <summary>c"...": an [N x i8] array of bytes.</summary>
internal sealed class ConstantBytes(ImmutableArray<byte> bytes) : Constant(new ArrayType(LLVMType.I8, bytes.Length))
{
    public ImmutableArray<byte> Bytes { get; } = bytes;
}

internal sealed class ConstantArray : Constant
{
    public ConstantArray(LLVMType elementType, ImmutableArray<Constant> elements) : base(new ArrayType(elementType, elements.Length))
    {
        foreach (var element in elements)
        {
            if (!element.Type.Equals(elementType))
                throw new ArgumentException($"a {element.Type} element in an array of {elementType}", nameof(elements));
        }
        Elements = elements;
    }

    public ImmutableArray<Constant> Elements { get; }
}

/// <summary>A constant of a literal or named struct type.</summary>
internal sealed class ConstantStruct : Constant
{
    public ConstantStruct(LLVMType type, ImmutableArray<Constant> elements) : base(type)
    {
        var elementTypes = type switch
        {
            StructType s => s.Elements,
            NamedStructType { Elements: { } e } => e,
            _ => throw new ArgumentException($"{type} isn't a struct type with a body", nameof(type)),
        };
        if (!elements.Select(e => e.Type).SequenceEqual(elementTypes))
            throw new ArgumentException($"elements ({string.Join(", ", elements.Select(e => e.Type))}) don't match {type}", nameof(elements));
        Elements = elements;
    }

    public ImmutableArray<Constant> Elements { get; }
}

/// <summary>
/// Inline assembly, used as a call's callee: call void asm sideeffect "hlt", ""(). Constraints
/// are LLVM's constraint string ("={ax},{dx}", ...); Asm uses $0, $1, ... for the operands.
/// </summary>
internal sealed class InlineAsm(FunctionType functionType, string asm, string constraints, bool hasSideEffects) : Value(LLVMType.Ptr)
{
    public FunctionType FunctionType { get; } = functionType;
    public string Asm { get; } = asm;
    public string Constraints { get; } = constraints;
    public bool HasSideEffects { get; } = hasSideEffects;
}
