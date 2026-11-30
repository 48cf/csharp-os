using Csosc.Compilation;
using Csosc.LLVM;
using Csosc.TypeSystem;
using LLVMType = Csosc.LLVM.LLVMType;

namespace Csosc.CodeGen;

/// <summary>
/// System.Nullable&lt;T&gt; (C#'s T?), which boxes as no other struct does: one without a value
/// becomes null, and one with a value the boxed T. Unboxing turns null and boxed Ts back into T?s.
/// </summary>
internal static class Nullables
{
    public static bool IsNullable(TypeDesc type) => type is MetadataType { Namespace: "System", Name: "Nullable`1", Instantiation.Length: 1 };

    /// <summary>What boxing a value of the type makes: for a T?, a boxed T.</summary>
    public static TypeDesc BoxedType(TypeDesc type) => IsNullable(type) ? ((MetadataType)type).Instantiation[0] : type;
}

internal sealed partial class MethodCompiler
{
    /// <summary>The offsets of a Nullable&lt;T&gt;'s hasValue and value fields.</summary>
    private (int HasValue, int Value) NullableLayout(MetadataType nullable)
    {
        var fields = _types.GetLayout(nullable).Fields;
        int Offset(string name) => fields.FirstOrDefault(f => f.Key.Name == name).Value?.Offset
            ?? throw new CompilationException($"System.Nullable<T> has no {name} field, which csosc needs");
        return (Offset("hasValue"), Offset("value"));
    }

    /// <summary>
    /// box T?: null without a value, else a boxed T. Followed by brtrue or brfalse (a null
    /// test), it's just whether it has a value, without boxing.
    /// </summary>
    private void BoxNullable(StackValue nullable, MetadataType type, bool onlyTested)
    {
        var (hasValueOffset, valueOffset) = NullableLayout(type);
        var hasValue = _builder.Load(LLVMType.I8, _builder.GetElementPtr(LLVMType.I8, nullable.Value, [ConstantInt.Get(_types.NativeInt, hasValueOffset)]));
        if (onlyTested)
        {
            Push(_builder.Cast(CastOp.ZExt, hasValue, LLVMType.I32), StackKind.Int32);
            return;
        }

        var underlying = (MetadataType)type.Instantiation[0];
        var box = _function.AppendBlock("box");
        var join = _function.AppendBlock("boxed");
        var before = _builder.Block!;
        _builder.CondBr(_builder.ICmp(IntPredicate.Ne, hasValue, ConstantInt.Get(LLVMType.I8, 0)), box, join);
        _builder.PositionAtEnd(box);
        var boxed = NewObject(underlying);
        var value = _builder.GetElementPtr(LLVMType.I8, nullable.Value, [ConstantInt.Get(_types.NativeInt, valueOffset)]);
        StoreValue(LoadValue(value, underlying), BoxedValue(boxed), underlying);
        var boxedEnd = _builder.Block!;
        _builder.Br(join);
        _builder.PositionAtEnd(join);
        var result = _builder.Phi(LLVMType.Ptr);
        result.AddIncoming(new ConstantNull(LLVMType.Ptr), before);
        result.AddIncoming(boxed, boxedEnd);
        Push(result, StackKind.Ref);
    }

    /// <summary>unbox.any T?: null is a T? without a value; a boxed T, one with it; anything else throws InvalidCastException.</summary>
    private void UnboxNullable(StackValue instance, MetadataType type)
    {
        var (hasValueOffset, valueOffset) = NullableLayout(type);
        var underlying = (MetadataType)type.Instantiation[0];
        var result = ZeroedTemporary(type);
        var unbox = _function.AppendBlock("unbox");
        var join = _function.AppendBlock("unboxed");
        _builder.CondBr(_builder.ICmp(IntPredicate.Ne, instance.Value, new ConstantNull(LLVMType.Ptr)), unbox, join);
        _builder.PositionAtEnd(unbox);
        var checkedInstance = IsInstanceOf(instance.Value, underlying);
        ThrowIf(_builder.ICmp(IntPredicate.Eq, checkedInstance, new ConstantNull(LLVMType.Ptr)), ThrowKind.InvalidCast);
        StoreValue(LoadValue(BoxedValue(checkedInstance), underlying),
            _builder.GetElementPtr(LLVMType.I8, result, [ConstantInt.Get(_types.NativeInt, valueOffset)]), underlying);
        _builder.Store(ConstantInt.Get(LLVMType.I8, 1), _builder.GetElementPtr(LLVMType.I8, result, [ConstantInt.Get(_types.NativeInt, hasValueOffset)]));
        _builder.Br(join);
        _builder.PositionAtEnd(join);
        _stack.Add(new StackValue(result, StackKind.ValueType, type));
    }
}
