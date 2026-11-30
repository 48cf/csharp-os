using Csosc.Compilation;
using Csosc.LLVM;
using Csosc.TypeSystem;
using LLVMType = Csosc.LLVM.LLVMType;
using TSArrayType = Csosc.TypeSystem.ArrayType;

namespace Csosc.CodeGen;

/// <summary>
/// The core library's [Intrinsic] methods that aren't instructions: low-level operations on
/// references (Unsafe, MemoryMarshal, RuntimeHelpers), allocating strings, and choosing the
/// default comparer for a type.
/// </summary>
internal static class LibraryIntrinsics
{
    private const string CompilerServices = "System.Runtime.CompilerServices";

    /// <summary>The method's type, without its type arguments, and name: "System.Runtime.CompilerServices.Unsafe.Add".</summary>
    public static string Key(MethodDesc method) => $"{method.OwningType.Namespace}.{method.OwningType.Name}.{method.Name}";

    /// <summary>Where a TypeInfo's Name is (Csos.Runtime.TypeInfo).</summary>
    public const int TypeInfoNameOffset = 48;
    /// <summary>Where a TypeInfo's EnumInfo is.</summary>
    public const int TypeInfoEnumInfoOffset = 56;
    /// <summary>Where a TypeInfo's BaseSize is.</summary>
    public const int TypeInfoBaseSizeOffset = 8;

    /// <summary>EqualityComparer&lt;T&gt;.CreateDefault() and Comparer&lt;T&gt;.CreateDefault().</summary>
    public static bool IsCreateDefaultComparer(MethodDesc method) =>
        method.IsIntrinsic && method.Name == "CreateDefault" && method.OwningType.Namespace == "System.Collections.Generic"
        && method.OwningType.Name is "EqualityComparer`1" or "Comparer`1";

    /// <summary>
    /// The comparer CreateDefault makes for its T, which csosc knows at compile time: for an
    /// EqualityComparer, GenericEqualityComparer&lt;T&gt; if T implements IEquatable&lt;T&gt;
    /// (so comparing doesn't box), else ObjectEqualityComparer&lt;T&gt;; for a Comparer,
    /// GenericComparer&lt;T&gt; if T implements IComparable&lt;T&gt;, else ObjectComparer&lt;T&gt;.
    /// </summary>
    public static (MetadataType Type, MethodDesc Constructor) DefaultComparer(MethodDesc createDefault)
    {
        var context = createDefault.Module.Context;
        var t = createDefault.OwningType.Instantiation[0];
        bool equality = createDefault.OwningType.Name == "EqualityComparer`1";
        string interfaceName = equality ? "IEquatable`1" : "IComparable`1";
        bool generic = t is MetadataType metadataType
            && VirtualMethods.AllInterfaces(metadataType).Any(i => i.Namespace == "System" && i.Name == interfaceName && i.Instantiation[0] == t);
        string name = (generic, equality) switch
        {
            (true, true) => "GenericEqualityComparer`1",
            (false, true) => "ObjectEqualityComparer`1",
            (true, false) => "GenericComparer`1",
            (false, false) => "ObjectComparer`1",
        };
        var definition = createDefault.OwningType.Module.GetType("System.Collections.Generic", name)
            ?? throw new CompilationException($"{createDefault} needs System.Collections.Generic.{name}, which the core library doesn't define");
        var type = context.GetInstantiatedType(definition, [t]);
        var constructor = type.DefaultConstructor ?? throw new CompilationException($"{type} has no constructor without parameters");
        return (type, constructor);
    }

    /// <summary>String.FastAllocateString(int): a new string of that many characters, all '\0'.</summary>
    public static bool IsFastAllocateString(MethodDesc method) =>
        method.IsIntrinsic && method.Name == "FastAllocateString" && method.OwningType is { Namespace: "System", Name: "String" };

    /// <summary>Whether the intrinsic checks an object reference for null (so can throw NullReferenceException).</summary>
    public static bool ChecksForNull(MethodDesc method) => Key(method) is
        CompilerServices + ".RuntimeHelpers.GetMethodTable" or CompilerServices + ".RuntimeHelpers.GetTypeName"
        or CompilerServices + ".RuntimeHelpers.InitializeArray"
        or CompilerServices + ".RuntimeHelpers.GetBoxedValueSize" or CompilerServices + ".RuntimeHelpers.GetEnumInfo";
}

/// <summary>
/// String's constructors. A string is allocated at its length, so its constructors can't run on
/// an object allocated beforehand, as newobj would: String declares them extern, each next to a
/// static method named Ctor with the same parameters that makes the string, and csosc calls that.
/// </summary>
internal static class StringConstructors
{
    /// <summary>The static Ctor method that stands in for one of String's constructors; null for any other method.</summary>
    public static MethodDesc? Replacement(MethodDesc constructor)
    {
        if (constructor.Name != ".ctor" || constructor.OwningType is not { Namespace: "System", Name: "String" } stringType)
            return null;
        return stringType.Methods.FirstOrDefault(m => m.Name == "Ctor" && m.IsStatic
                && m.Signature.ParameterTypes.SequenceEqual(constructor.Signature.ParameterTypes))
            ?? throw new CompilationException($"System.String has no static Ctor method to make strings with {constructor}");
    }
}

internal sealed partial class MethodCompiler
{
    /// <summary>Emits a call to one of the core library's intrinsics; false if the method isn't one.</summary>
    private bool CallLibraryIntrinsic(MethodDesc target)
    {
        var instantiation = target.Instantiation;
        switch (LibraryIntrinsics.Key(target))
        {
            // Unsafe: references reinterpreted and moved, unchecked.
            case "System.Runtime.CompilerServices.Unsafe.As" or "System.Runtime.CompilerServices.Unsafe.AsRef":
                Push(Address(Pop()), StackKind.Ref);
                return true;
            case "System.Runtime.CompilerServices.Unsafe.Add":
            {
                var offset = Pop();
                var reference = Address(Pop());
                var bytes = _builder.Binary(BinaryOp.Mul, Coerce(new StackValue(IntegerValue(offset), IntegerKind(offset)), _types.NativeInt),
                    ConstantInt.Get(_types.NativeInt, _types.SizeOf(instantiation[0])));
                Push(_builder.GetElementPtr(LLVMType.I8, reference, [bytes]), StackKind.Ref);
                return true;
            }
            case "System.Runtime.CompilerServices.Unsafe.AreSame":
            {
                var right = Address(Pop());
                var left = Address(Pop());
                Push(_builder.Cast(CastOp.ZExt, _builder.ICmp(IntPredicate.Eq, left, right), LLVMType.I32), StackKind.Int32);
                return true;
            }
            case "System.Runtime.CompilerServices.Unsafe.IsNullRef":
                Push(_builder.Cast(CastOp.ZExt, _builder.ICmp(IntPredicate.Eq, Address(Pop()), new ConstantNull(LLVMType.Ptr)), LLVMType.I32), StackKind.Int32);
                return true;
            case "System.Runtime.CompilerServices.Unsafe.NullRef":
                Push(new ConstantNull(LLVMType.Ptr), StackKind.Ref);
                return true;
            case "System.Runtime.CompilerServices.Unsafe.SizeOf":
                Push(ConstantInt.Get(LLVMType.I32, _types.SizeOf(instantiation[0])), StackKind.Int32);
                return true;

            // A reference to an array's first element (or where it would be), unchecked.
            case "System.Runtime.InteropServices.MemoryMarshal.GetArrayDataReference":
            {
                var array = Pop();
                Push(_builder.GetElementPtr(LLVMType.I8, array.Value, [ConstantInt.Get(_types.NativeInt, _generator.ArrayLayout().ElementsOffset)]), StackKind.Ref);
                return true;
            }

            case "System.Runtime.CompilerServices.RuntimeHelpers.InitializeArray":
            {
                var handle = Pop();
                var array = Pop();
                if (!_tokenFields.TryGetValue(handle.Value, out var field))
                    throw new NotSupportedException($"RuntimeHelpers.InitializeArray with a field handle that doesn't come right from ldtoken (in {_method})");
                NullCheck(array);
                var elements = _builder.GetElementPtr(LLVMType.I8, array.Value, [ConstantInt.Get(_types.NativeInt, _generator.ArrayLayout().ElementsOffset)]);
                _builder.Call(_generator.Memcpy, [elements, _generator.GetStaticField(field), ConstantInt.Get(_types.NativeInt, _types.SizeOf(field.FieldType)), ConstantInt.Bool(false)]);
                return true;
            }

            // What a TypeInfo says about an object's type.
            case "System.Runtime.CompilerServices.RuntimeHelpers.GetMethodTable":
            {
                var instance = Pop();
                NullCheck(instance);
                Push(_builder.Load(LLVMType.Ptr, instance.Value), StackKind.Ref);
                return true;
            }
            case "System.Runtime.CompilerServices.RuntimeHelpers.GetTypeName":
            {
                var instance = Pop();
                NullCheck(instance);
                var typeInfo = _builder.Load(LLVMType.Ptr, instance.Value);
                var name = _builder.GetElementPtr(LLVMType.I8, typeInfo, [ConstantInt.Get(_types.NativeInt, LibraryIntrinsics.TypeInfoNameOffset)]);
                Push(_builder.Load(LLVMType.Ptr, name), StackKind.Ref);
                return true;
            }
            case "System.Runtime.CompilerServices.RuntimeHelpers.GetEnumInfo":
            {
                var instance = Pop();
                NullCheck(instance);
                var typeInfo = _builder.Load(LLVMType.Ptr, instance.Value);
                Push(_builder.Load(LLVMType.Ptr, _builder.GetElementPtr(LLVMType.I8, typeInfo,
                    [ConstantInt.Get(_types.NativeInt, LibraryIntrinsics.TypeInfoEnumInfoOffset)])), StackKind.Ref);
                return true;
            }
            case "System.Runtime.CompilerServices.RuntimeHelpers.GetBoxedValueSize":
            {
                var instance = Pop();
                NullCheck(instance);
                var typeInfo = _builder.Load(LLVMType.Ptr, instance.Value);
                var baseSize = _builder.Load(LLVMType.I32, _builder.GetElementPtr(LLVMType.I8, typeInfo,
                    [ConstantInt.Get(_types.NativeInt, LibraryIntrinsics.TypeInfoBaseSizeOffset)]));
                Push(_builder.Binary(BinaryOp.Sub, baseSize, ConstantInt.Get(LLVMType.I32, _types.ObjectHeaderSize)), StackKind.Int32);
                return true;
            }
        }

        if (LibraryIntrinsics.IsFastAllocateString(target))
        {
            var length = Coerce(new StackValue(IntegerValue(Pop()), StackKind.NativeInt), _types.NativeInt);
            var newArray = _generator.GetFunction(_generator.Runtime.NewArray($"allocating a string in {_method}"));
            var stringType = _generator.Context.GetWellKnownType("System", "String");
            var result = EmitCall(newArray, [_generator.GetTypeInfo(stringType), length]);
            _nonNull.Add(result);
            Push(result, StackKind.Ref);
            return true;
        }
        if (LibraryIntrinsics.IsCreateDefaultComparer(target))
        {
            NewObject(LibraryIntrinsics.DefaultComparer(target).Constructor);
            return true;
        }
        return false;
    }
}
