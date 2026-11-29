using System.Reflection.Metadata;
using Csosc.TypeSystem;
using IntegerType = Csosc.LLVM.IntegerType;
using LLVMType = Csosc.LLVM.LLVMType;

namespace Csosc.CodeGen;

/// <summary>
/// What a value is while on IL's evaluation stack (ECMA-335 I.12.3.2.1): small integers are
/// widened to Int32 there, and every kind of pointer (unmanaged, managed and object references)
/// is a Ref, an LLVM ptr.
/// </summary>
internal enum StackKind { Int32, Int64, NativeInt, Float, Ref }

/// <summary>How a value narrower than 32 bits is widened when loaded: sbyte and short sign-extend, the rest zero-extend.</summary>
internal enum Extension { None, Sign, Zero }

/// <summary>How .NET types are represented in LLVM.</summary>
internal sealed class TypeLowering(TypeSystemContext context, Target target)
{
    public IntegerType NativeInt { get; } = IntegerType.Get(target.PointerBits);

    /// <summary>The LLVM type of a local, argument, return value or memory location of the type.</summary>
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
        return type switch
        {
            PointerType or ByRefType or FunctionPointerType or ArrayType => LLVMType.Ptr,
            MetadataType { IsValueType: false } => LLVMType.Ptr,
            MetadataType t => throw new NotSupportedException($"structs ({t})"),
            _ => throw new NotSupportedException($"values of type {type}"),
        };
    }

    public StackKind Kind(TypeDesc type) => Primitive(type) switch
    {
        PrimitiveTypeCode.Boolean or PrimitiveTypeCode.Char or PrimitiveTypeCode.SByte or PrimitiveTypeCode.Byte
            or PrimitiveTypeCode.Int16 or PrimitiveTypeCode.UInt16 or PrimitiveTypeCode.Int32 or PrimitiveTypeCode.UInt32 => StackKind.Int32,
        PrimitiveTypeCode.Int64 or PrimitiveTypeCode.UInt64 => StackKind.Int64,
        PrimitiveTypeCode.IntPtr or PrimitiveTypeCode.UIntPtr => StackKind.NativeInt,
        PrimitiveTypeCode.Single or PrimitiveTypeCode.Double => StackKind.Float,
        PrimitiveTypeCode.Void => throw new InvalidOperationException("void has no stack kind"),
        _ => Storage(type) is Csosc.LLVM.PointerType ? StackKind.Ref : throw new NotSupportedException($"values of type {type}"),
    };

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
        StackKind.Ref => LLVMType.Ptr,
        _ => throw new ArgumentException($"{kind} has no single LLVM type", nameof(kind)),
    };

    /// <summary>The type's primitive code; an enum's is its underlying type's.</summary>
    private PrimitiveTypeCode? Primitive(TypeDesc type)
    {
        if (type is MetadataType { IsEnum: true } e)
            type = e.Fields.First(f => !f.IsStatic).FieldType;
        return context.GetPrimitiveTypeCode(type);
    }
}
