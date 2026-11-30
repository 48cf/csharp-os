using System.Reflection.Emit;
using Csosc.LLVM;
using ILInstruction = Csosc.IL.Instruction;
using MethodDesc = Csosc.TypeSystem.MethodDesc;

namespace Csosc.CodeGen;

/// <summary>
/// Where System.Delegate's and System.MulticastDelegate's fields are, which csosc's delegate
/// code reads and writes.
/// </summary>
internal sealed record DelegateLayout(int TargetOffset, int MethodPointerOffset, int InvocationListOffset, int InvocationCountOffset);

/// <summary>
/// Delegates. C# declares a delegate type's constructor and Invoke without bodies; csosc
/// compiles the constructor inline wherever a delegate is created, and gives Invoke a body:
/// call _methodPtr with _target as the first argument, or, for a delegate made with +=, call
/// each delegate in its invocation list. (BeginInvoke and EndInvoke aren't supported.)
/// </summary>
internal sealed partial class CodeGenerator
{
    private readonly Dictionary<MethodDesc, Function> _openStaticStubs = [];
    private DelegateLayout? _delegateLayout;

    public DelegateLayout GetDelegateLayout()
    {
        if (_delegateLayout != null)
            return _delegateLayout;
        int Offset(string typeName, string fieldName)
        {
            var type = Context.GetWellKnownType("System", typeName);
            return Types.GetLayout(type).Fields.FirstOrDefault(f => f.Key.Name == fieldName && f.Key.OwningType == type).Value?.Offset
                ?? throw new CompilationException($"System.{typeName} has no {fieldName} field, which csosc needs");
        }
        return _delegateLayout = new DelegateLayout(
            Offset("Delegate", "_target"), Offset("Delegate", "_methodPtr"),
            Offset("MulticastDelegate", "_invocationList"), Offset("MulticastDelegate", "_invocationCount"));
    }

    /// <summary>
    /// A function that takes a first argument it ignores (a delegate's _target), then calls the
    /// static method with the rest: what a delegate of a static method calls.
    /// </summary>
    public Function GetOpenStaticStub(MethodDesc method)
    {
        if (_openStaticStubs.TryGetValue(method, out var stub))
            return stub;

        var target = GetFunction(method);
        int self = ReturnsThroughPointer(method) ? 1 : 0;
        var parameters = target.FunctionType.ParameterTypes.Insert(self, LLVMType.Ptr);
        stub = Module.AddFunction(target.Name + ".<delegate stub>", new FunctionType(target.FunctionType.ReturnType, parameters));
        stub.Linkage = Linkage.Internal;
        AddFunctionAttributes(stub);
        stub.ReturnAttributes.AddRange(target.ReturnAttributes);
        for (int i = 0; i < target.Arguments.Length; i++)
            stub.Arguments[i < self ? i : i + 1].Attributes.AddRange(target.Arguments[i].Attributes);

        var builder = new IRBuilder();
        builder.PositionAtEnd(stub.AppendBlock());
        var arguments = stub.Arguments.Where((_, i) => i != self).Select(a => (Value)a).ToArray();
        var call = builder.Call(target, [.. arguments]);
        if (call.Type is VoidType)
            builder.RetVoid();
        else
            builder.Ret(call);
        return _openStaticStubs[method] = stub;
    }

    /// <summary>Gives a delegate type's Invoke its body.</summary>
    private void CompileDelegateInvoke(MethodDesc invoke, Function function)
    {
        var layout = GetDelegateLayout();
        var (_, elementsOffset) = ArrayLayout();
        int self = ReturnsThroughPointer(invoke) ? 1 : 0;
        var arguments = function.Arguments.Select(a => (Value)a).ToArray();
        var @this = function.Arguments[self];
        bool returnsValue = function.FunctionType.ReturnType is not VoidType;

        var entry = function.AppendBlock("entry");
        var single = function.AppendBlock("single");
        var multiple = function.AppendBlock("multiple");
        var loop = function.AppendBlock("loop");
        var body = function.AppendBlock("body");
        var done = function.AppendBlock("done");
        var builder = new IRBuilder();
        Value Field(int offset) => builder.GetElementPtr(LLVMType.I8, @this, [ConstantInt.Get(Types.NativeInt, offset)]);

        builder.PositionAtEnd(entry);
        var index = builder.Alloca(LLVMType.I32, name: "index");
        var result = returnsValue ? builder.Alloca(function.FunctionType.ReturnType, name: "result") : null;
        // Each delegate in the list gets its own copy of struct arguments, which it may change.
        var copies = invoke.Signature.ParameterTypes
            .Select(t => Types.IsStruct(t) ? builder.Alloca(Types.Storage(t), Types.AlignmentOf(t), "copy") : null).ToArray();
        var list = builder.Load(LLVMType.Ptr, Field(layout.InvocationListOffset), name: "list");
        builder.CondBr(builder.ICmp(IntPredicate.Eq, list, new ConstantNull(LLVMType.Ptr)), single, multiple);

        // One method: _methodPtr(_target, the arguments).
        builder.PositionAtEnd(single);
        var target = builder.Load(LLVMType.Ptr, Field(layout.TargetOffset), name: "target");
        var methodPointer = builder.Load(LLVMType.Ptr, Field(layout.MethodPointerOffset), name: "method");
        var direct = (Value[])arguments.Clone();
        direct[self] = target;
        var call = builder.Call(function.FunctionType, methodPointer, [.. direct]);
        // A call through a pointer says what the callee's parameters are itself (sret, extensions):
        // the target's are Invoke's own.
        call.ReturnAttributes.AddRange(function.ReturnAttributes);
        for (int a = 0; a < function.Arguments.Length; a++)
            call.ArgumentAttributes[a].AddRange(function.Arguments[a].Attributes.Where(attribute => attribute != "noalias"));
        if (returnsValue)
            builder.Ret(call);
        else
            builder.RetVoid();

        // Several: each delegate in the list in turn, returning what the last one returns.
        builder.PositionAtEnd(multiple);
        var count = builder.Load(LLVMType.I32, Field(layout.InvocationCountOffset), name: "count");
        builder.Store(ConstantInt.Get(LLVMType.I32, 0), index);
        builder.Br(loop);

        builder.PositionAtEnd(loop);
        var i = builder.Load(LLVMType.I32, index, name: "i");
        builder.CondBr(builder.ICmp(IntPredicate.Slt, i, count), body, done);

        builder.PositionAtEnd(body);
        var offset = builder.Binary(BinaryOp.Mul, builder.Cast(CastOp.ZExt, i, Types.NativeInt), ConstantInt.Get(Types.NativeInt, Types.PointerSize));
        var elements = builder.GetElementPtr(LLVMType.I8, list, [ConstantInt.Get(Types.NativeInt, elementsOffset)]);
        var element = builder.Load(LLVMType.Ptr, builder.GetElementPtr(LLVMType.I8, elements, [offset]), name: "delegate");
        var each = (Value[])arguments.Clone();
        each[self] = element;
        var parameterTypes = invoke.Signature.ParameterTypes;
        for (int p = 0; p < parameterTypes.Length; p++)
        {
            if (copies[p] is not { } copy)
                continue;
            int argument = self + 1 + p;
            builder.Call(Memcpy, [copy, arguments[argument], ConstantInt.Get(Types.NativeInt, Types.SizeOf(parameterTypes[p])), ConstantInt.Bool(false)]);
            each[argument] = copy;
        }
        var eachCall = builder.Call(function, [.. each]);
        if (result != null)
            builder.Store(eachCall, result);
        builder.Store(builder.Binary(BinaryOp.Add, i, ConstantInt.Get(LLVMType.I32, 1)), index);
        builder.Br(loop);

        builder.PositionAtEnd(done);
        if (result != null)
            builder.Ret(builder.Load(function.FunctionType.ReturnType, result));
        else
            builder.RetVoid();
    }
}

internal sealed partial class MethodCompiler
{
    /// <summary>
    /// newobj of a delegate type's constructor, with the target and the function pointer on the
    /// stack. The pointer must come right from ldftn or ldvirtftn (as ECMA-335 requires for
    /// verifiable code, and C# always does), which tells which method it is: a static one
    /// gets a stub that drops the target, unless the delegate is closed over its first argument
    /// (the target); a value type's method one that unboxes it.
    /// </summary>
    private void NewDelegate(MethodDesc constructor, int offset)
    {
        var delegateType = constructor.OwningType;
        if (constructor.Name != ".ctor")
            throw new NotSupportedException($"{constructor} (in {_method})");
        int index = _indexByOffset[offset];
        var previous = index > 0 && !_blockStarts.Contains(offset) ? _il[index - 1] : (ILInstruction?)null;
        if (previous is not { } loadFunction || (loadFunction.OpCode != OpCodes.Ldftn && loadFunction.OpCode != OpCodes.Ldvirtftn))
            throw new NotSupportedException($"creating a {delegateType} from a function pointer that doesn't come right from ldftn or ldvirtftn (in {_method})");

        var method = ResolveMethod(loadFunction.Operand);
        var function = Pop();
        var target = Pop();
        Value pointer = function.Value;
        Value targetValue = target.Value;
        if (loadFunction.OpCode == OpCodes.Ldvirtftn)
        {
            // ldvirtftn found the override (a stub that unboxes, for a boxed value type's) and checked the target.
        }
        else if (method.IsStatic)
        {
            var invoke = delegateType.Methods.FirstOrDefault(m => m.Name == "Invoke" && !m.IsStatic)
                ?? throw new CompilationException($"delegate type {delegateType} has no Invoke method");
            if (method.Signature.ParameterTypes.Length == invoke.Signature.ParameterTypes.Length)
            {
                pointer = _generator.GetOpenStaticStub(method);
                targetValue = new ConstantNull(LLVMType.Ptr);
            }
        }
        else
        {
            // .NET throws ArgumentException here; csos a NullReferenceException.
            NullCheck(target);
            if (method.OwningType.IsValueType)
                pointer = _generator.GetUnboxingStub(method);
        }

        var instance = NewObject(delegateType);
        var layout = _generator.GetDelegateLayout();
        _builder.Store(Coerce(new StackValue(targetValue, StackKind.Ref), LLVMType.Ptr),
            _builder.GetElementPtr(LLVMType.I8, instance, [ConstantInt.Get(_types.NativeInt, layout.TargetOffset)]));
        _builder.Store(pointer, _builder.GetElementPtr(LLVMType.I8, instance, [ConstantInt.Get(_types.NativeInt, layout.MethodPointerOffset)]));
        Push(instance, StackKind.Ref);
    }
}
