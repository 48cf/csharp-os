using System.Collections.Immutable;
using System.Reflection.Metadata;

namespace Csosc.TypeSystem;

/// <summary>
/// A type. TypeSystemContext interns them, one instance per distinct type, so they compare by
/// reference.
/// </summary>
internal abstract class TypeDesc
{
    /// <summary>
    /// Whether the type still has generic parameters in it (!0, !!0, or an uninstantiated generic
    /// type like List&lt;T&gt;), so isn't a type values can have until they're substituted.
    /// </summary>
    public abstract bool ContainsGenericParameters { get; }

    public abstract override string ToString();
}

/// <summary>T*</summary>
internal sealed class PointerType(TypeDesc elementType) : TypeDesc
{
    public TypeDesc ElementType { get; } = elementType;
    public override bool ContainsGenericParameters => ElementType.ContainsGenericParameters;
    public override string ToString() => ElementType + "*";
}

/// <summary>ref T (a managed pointer: IL's T&amp;)</summary>
internal sealed class ByRefType(TypeDesc elementType) : TypeDesc
{
    public TypeDesc ElementType { get; } = elementType;
    public override bool ContainsGenericParameters => ElementType.ContainsGenericParameters;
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
    public override bool ContainsGenericParameters => ElementType.ContainsGenericParameters;
    public override string ToString() => IsSzArray ? ElementType + "[]" : $"{ElementType}[{new string(',', Rank - 1)}]";
}

/// <summary>
/// A generic parameter as a signature refers to it: by position, in the enclosing type's (!0)
/// or method's (!!0) parameter list.
/// </summary>
internal sealed class GenericParameterType(GenericParameterKind kind, int index) : TypeDesc
{
    public GenericParameterKind Kind { get; } = kind;
    public int Index { get; } = index;
    public override bool ContainsGenericParameters => true;
    public override string ToString() => (Kind == GenericParameterKind.Type ? "!" : "!!") + Index;
}

internal enum GenericParameterKind { Type, Method }

/// <summary>
/// What generic parameters stand for where a signature or a method's IL uses them: !0, !1, ...
/// for TypeArguments, !!0, !!1, ... for MethodArguments. Parameters with no arguments given
/// (an empty or default list) stay as they are.
/// </summary>
internal readonly record struct GenericContext(ImmutableArray<TypeDesc> TypeArguments, ImmutableArray<TypeDesc> MethodArguments)
{
    public bool IsEmpty => TypeArguments.IsDefaultOrEmpty && MethodArguments.IsDefaultOrEmpty;
}

/// <summary>delegate*&lt;...&gt;</summary>
internal sealed class FunctionPointerType(MethodSignature<TypeDesc> signature) : TypeDesc
{
    public MethodSignature<TypeDesc> Signature { get; } = signature;
    public override bool ContainsGenericParameters =>
        Signature.ReturnType.ContainsGenericParameters || Signature.ParameterTypes.Any(p => p.ContainsGenericParameters);
    public override string ToString() =>
        $"delegate*<{string.Join(", ", Signature.ParameterTypes.Append(Signature.ReturnType))}>";
}
