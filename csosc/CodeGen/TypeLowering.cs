using System.Numerics;
using System.Reflection.Metadata;
using Csosc.TypeSystem;
using IntegerType = Csosc.LLVM.IntegerType;
using LLVMArrayType = Csosc.LLVM.ArrayType;
using LLVMType = Csosc.LLVM.LLVMType;

namespace Csosc.CodeGen;

/// <summary>
/// What a value is while on IL's evaluation stack (ECMA-335 I.12.3.2.1): small integers are
/// widened to Int32 there, and every kind of pointer (unmanaged, managed and object references)
/// is a Ref, an LLVM ptr. A ValueType (a struct) is represented by a pointer to a copy of it.
/// </summary>
internal enum StackKind { Int32, Int64, NativeInt, Float, Ref, ValueType }

/// <summary>How a value narrower than 32 bits is widened when loaded: sbyte and short sign-extend, the rest zero-extend.</summary>
internal enum Extension { None, Sign, Zero }

/// <summary>Where a field is, from the start of its struct (or object).</summary>
internal sealed record FieldLayout(int Offset, int Alignment);

/// <summary>
/// The layout of a struct's fields, or of an object's: an object starts with a header (the
/// pointer to its type), then its base class's fields, then its own.
/// </summary>
internal sealed record TypeLayout(int Size, int Alignment, IReadOnlyDictionary<FieldDesc, FieldLayout> Fields);

/// <summary>How .NET types are represented in LLVM, and how they're laid out in memory.</summary>
internal sealed class TypeLowering(TypeSystemContext context, Target target)
{
    private readonly Dictionary<MetadataType, TypeLayout> _layouts = [];
    private readonly HashSet<MetadataType> _laying = [];

    public IntegerType NativeInt { get; } = IntegerType.Get(target.PointerBits);
    public int PointerSize => target.PointerBits / 8;
    /// <summary>The object header: the pointer to the object's type.</summary>
    public int ObjectHeaderSize => PointerSize;

    /// <summary>A struct: a value type other than a primitive or an enum, kept in memory and copied whole.</summary>
    public bool IsStruct(TypeDesc type) =>
        type is MetadataType { IsValueType: true, IsEnum: false } && context.GetPrimitiveTypeCode(type) == null;

    /// <summary>Whether a value of the type is a reference to an object, which the garbage collector follows.</summary>
    public bool IsObjectReference(TypeDesc type) => type is ArrayType or MetadataType { IsValueType: false };

    /// <summary>
    /// Adds where a value of the type, at offset, holds object references: offset itself for a
    /// reference, its fields' (recursively) for a struct. Pointers and byrefs don't count.
    /// </summary>
    public void AddReferenceOffsets(TypeDesc type, int offset, List<int> offsets)
    {
        if (IsObjectReference(type))
        {
            offsets.Add(offset);
        }
        else if (IsStruct(type))
        {
            foreach (var (field, layout) in GetLayout((MetadataType)type).Fields.OrderBy(f => f.Value.Offset))
                AddReferenceOffsets(field.FieldType, offset + layout.Offset, offsets);
        }
    }

    /// <summary>The LLVM type of the type's values in memory: locals, fields, array elements. A struct is its bytes.</summary>
    public LLVMType Storage(TypeDesc type)
    {
        if (Primitive(type) is { } code)
        {
            return code switch
            {
                PrimitiveTypeCode.Void => LLVMType.Void,
                PrimitiveTypeCode.Boolean or PrimitiveTypeCode.SByte or PrimitiveTypeCode.Byte => LLVMType.I8,
                PrimitiveTypeCode.Char or PrimitiveTypeCode.Int16 or PrimitiveTypeCode.UInt16 => LLVMType.I16,
                PrimitiveTypeCode.Int32 or PrimitiveTypeCode.UInt32 => LLVMType.I32,
                PrimitiveTypeCode.Int64 or PrimitiveTypeCode.UInt64 => LLVMType.I64,
                PrimitiveTypeCode.IntPtr or PrimitiveTypeCode.UIntPtr => NativeInt,
                PrimitiveTypeCode.Single => LLVMType.Float,
                PrimitiveTypeCode.Double => LLVMType.Double,
                PrimitiveTypeCode.String or PrimitiveTypeCode.Object => LLVMType.Ptr,
                _ => throw new NotSupportedException($"values of type {type}"),
            };
        }
        if (IsStruct(type))
            return new LLVMArrayType(LLVMType.I8, SizeOf(type));
        return type switch
        {
            PointerType or ByRefType or FunctionPointerType or ArrayType => LLVMType.Ptr,
            MetadataType { IsValueType: false } => LLVMType.Ptr,
            _ when type.ContainsGenericParameters => throw new InvalidOperationException($"{type} has generic parameters, so no values"),
            _ => throw new NotSupportedException($"values of type {type}"),
        };
    }

    /// <summary>The LLVM type an argument of the type is passed as: structs by pointer to a copy.</summary>
    public LLVMType Parameter(TypeDesc type) => IsStruct(type) ? LLVMType.Ptr : Storage(type);

    public StackKind Kind(TypeDesc type)
    {
        if (IsStruct(type))
            return StackKind.ValueType;
        return Primitive(type) switch
        {
            PrimitiveTypeCode.Boolean or PrimitiveTypeCode.Char or PrimitiveTypeCode.SByte or PrimitiveTypeCode.Byte
                or PrimitiveTypeCode.Int16 or PrimitiveTypeCode.UInt16 or PrimitiveTypeCode.Int32 or PrimitiveTypeCode.UInt32 => StackKind.Int32,
            PrimitiveTypeCode.Int64 or PrimitiveTypeCode.UInt64 => StackKind.Int64,
            PrimitiveTypeCode.IntPtr or PrimitiveTypeCode.UIntPtr => StackKind.NativeInt,
            PrimitiveTypeCode.Single or PrimitiveTypeCode.Double => StackKind.Float,
            PrimitiveTypeCode.Void => throw new InvalidOperationException("void has no stack kind"),
            _ => Storage(type) is Csosc.LLVM.PointerType ? StackKind.Ref : throw new NotSupportedException($"values of type {type}"),
        };
    }

    public Extension Extension(TypeDesc type) => Primitive(type) switch
    {
        PrimitiveTypeCode.SByte or PrimitiveTypeCode.Int16 => CodeGen.Extension.Sign,
        PrimitiveTypeCode.Boolean or PrimitiveTypeCode.Byte or PrimitiveTypeCode.Char or PrimitiveTypeCode.UInt16 => CodeGen.Extension.Zero,
        _ => CodeGen.Extension.None,
    };

    /// <summary>The LLVM type a value of the kind has on the stack (for Float, either float or double).</summary>
    public LLVMType StackType(StackKind kind) => kind switch
    {
        StackKind.Int32 => LLVMType.I32,
        StackKind.Int64 => LLVMType.I64,
        StackKind.NativeInt => NativeInt,
        StackKind.Ref or StackKind.ValueType => LLVMType.Ptr,
        _ => throw new ArgumentException($"{kind} has no single LLVM type", nameof(kind)),
    };

    /// <summary>How many bytes a value of the type takes in memory (sizeof).</summary>
    public int SizeOf(TypeDesc type) => IsStruct(type) ? GetLayout((MetadataType)type).Size : PrimitiveSize(type);

    /// <summary>The alignment a value of the type needs in memory.</summary>
    public int AlignmentOf(TypeDesc type) => IsStruct(type) ? GetLayout((MetadataType)type).Alignment : PrimitiveSize(type);

    /// <summary>
    /// The layout of a struct's or class's instance fields. Fields go in declaration order, each
    /// aligned to its natural alignment (at most Pack), or at its [FieldOffset] in an explicit
    /// layout; the size is rounded up to the alignment, and to at least [StructLayout(Size)].
    /// </summary>
    public TypeLayout GetLayout(MetadataType type)
    {
        if (_layouts.TryGetValue(type, out var cached))
            return cached;
        if (type.ContainsGenericParameters)
            throw new InvalidOperationException($"{type} has generic parameters, so no layout");
        if (!_laying.Add(type))
            throw new CompilationException($"{type} contains itself");

        var fields = new Dictionary<FieldDesc, FieldLayout>();
        int end = 0;
        int alignment = 1;
        if (!type.IsValueType)
        {
            // An object: the header, then the base class's fields.
            if (type.BaseType is MetadataType baseType)
            {
                var baseLayout = GetLayout(baseType);
                foreach (var (field, layout) in baseLayout.Fields)
                    fields[field] = layout;
                end = baseLayout.Size;
            }
            else
            {
                end = ObjectHeaderSize;
            }
            alignment = PointerSize;
        }

        var (pack, minimumSize) = type.ClassLayout;
        foreach (var field in type.Fields)
        {
            if (field.IsStatic || field.IsLiteral)
                continue;
            int size = SizeOf(field.FieldType);
            int fieldAlignment = AlignmentOf(field.FieldType);
            if (pack > 0)
                fieldAlignment = Math.Min(fieldAlignment, pack);
            int offset;
            if (type.IsExplicitLayout)
            {
                offset = field.ExplicitOffset ?? throw new BadImageFormatException($"{field} has no [FieldOffset] in explicit layout {type}");
                // The field is only as aligned as its offset allows.
                if (offset != 0)
                    fieldAlignment = Math.Min(fieldAlignment, 1 << BitOperations.TrailingZeroCount(offset));
            }
            else
            {
                offset = AlignUp(end, fieldAlignment);
            }
            fields[field] = new FieldLayout(offset, fieldAlignment);
            end = Math.Max(end, offset + size);
            alignment = Math.Max(alignment, fieldAlignment);
        }

        // An empty struct still takes a byte, as in .NET.
        int totalSize = Math.Max(AlignUp(Math.Max(end, 1), alignment), minimumSize);
        _laying.Remove(type);
        return _layouts[type] = new TypeLayout(totalSize, alignment, fields);
    }

    private int PrimitiveSize(TypeDesc type) => Primitive(type) switch
    {
        PrimitiveTypeCode.Boolean or PrimitiveTypeCode.SByte or PrimitiveTypeCode.Byte => 1,
        PrimitiveTypeCode.Char or PrimitiveTypeCode.Int16 or PrimitiveTypeCode.UInt16 => 2,
        PrimitiveTypeCode.Int32 or PrimitiveTypeCode.UInt32 or PrimitiveTypeCode.Single => 4,
        PrimitiveTypeCode.Int64 or PrimitiveTypeCode.UInt64 or PrimitiveTypeCode.Double => 8,
        PrimitiveTypeCode.Void => throw new NotSupportedException("the size of void"),
        _ => Storage(type) is Csosc.LLVM.PointerType || Primitive(type) is PrimitiveTypeCode.IntPtr or PrimitiveTypeCode.UIntPtr
            ? PointerSize
            : throw new NotSupportedException($"the size of {type}"),
    };

    private static int AlignUp(int value, int alignment) => (value + alignment - 1) / alignment * alignment;

    /// <summary>The type's primitive code; an enum's is its underlying type's.</summary>
    private PrimitiveTypeCode? Primitive(TypeDesc type)
    {
        if (type is MetadataType { IsEnum: true } e)
            type = e.Fields.First(f => !f.IsStatic).FieldType;
        return context.GetPrimitiveTypeCode(type);
    }
}
