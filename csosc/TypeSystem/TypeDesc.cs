using System.Collections.Immutable;
using System.Reflection.Metadata;

namespace Csosc.TypeSystem;

/// <summary>
/// A type. TypeSystemContext interns them, one instance per distinct type, so they compare by
/// reference.
/// </summary>
internal abstract class TypeDesc
{
    public abstract override string ToString();
}

/// <summary>T*</summary>
internal sealed class PointerType(TypeDesc elementType) : TypeDesc
{
    public TypeDesc ElementType { get; } = elementType;
    public override string ToString() => ElementType + "*";
}

/// <summary>ref T (a managed pointer: IL's T&amp;)</summary>
internal sealed class ByRefType(TypeDesc elementType) : TypeDesc
{
    public TypeDesc ElementType { get; } = elementType;
    public override string ToString() => ElementType + "&";
}

/// <summary>
/// T[] when Rank is 1 and IsSzArray (a zero-based, single-dimensional "vector"); T[,] and so on
/// otherwise.
/// </summary>
internal sealed class ArrayType(TypeDesc elementType, int rank, bool isSzArray) : TypeDesc
{
    public TypeDesc ElementType { get; } = elementType;
    public int Rank { get; } = rank;
    public bool IsSzArray { get; } = isSzArray;
    public override string ToString() => IsSzArray ? ElementType + "[]" : $"{ElementType}[{new string(',', Rank - 1)}]";
}

/// <summary>A generic type definition applied to type arguments: List&lt;int&gt;.</summary>
internal sealed class InstantiatedType(MetadataType definition, ImmutableArray<TypeDesc> arguments) : TypeDesc
{
    public MetadataType Definition { get; } = definition;
    public ImmutableArray<TypeDesc> Arguments { get; } = arguments;
    public override string ToString() => $"{Definition}<{string.Join(", ", Arguments)}>";
}

/// <summary>
/// A generic parameter as a signature refers to it: by position, in the enclosing type's (!0)
/// or method's (!!0) parameter list.
/// </summary>
internal sealed class GenericParameterType(GenericParameterKind kind, int index) : TypeDesc
{
    public GenericParameterKind Kind { get; } = kind;
    public int Index { get; } = index;
    public override string ToString() => (Kind == GenericParameterKind.Type ? "!" : "!!") + Index;
}

internal enum GenericParameterKind { Type, Method }

/// <summary>delegate*&lt;...&gt;</summary>
internal sealed class FunctionPointerType(MethodSignature<TypeDesc> signature) : TypeDesc
{
    public MethodSignature<TypeDesc> Signature { get; } = signature;
    public override string ToString() =>
        $"delegate*<{string.Join(", ", Signature.ParameterTypes.Append(Signature.ReturnType))}>";
}
