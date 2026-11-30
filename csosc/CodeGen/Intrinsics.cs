using Csosc.LLVM;
using Csosc.TypeSystem;
using LLVMType = Csosc.LLVM.LLVMType;

namespace Csosc.CodeGen;

/// <summary>The [Intrinsic] methods csosc knows, and what they compile to; and [InlineAssembly] methods.</summary>
internal static class Intrinsics
{
    /// <summary>Csos.Hardware.Arch.IsX86_64 and the like: their value on the architecture, or null for any other method.</summary>
    public static bool? ArchitectureConstant(MethodDesc method, Architecture architecture)
    {
        if (!method.IsIntrinsic || method.OwningType.ToString() != "Csos.Hardware.Arch")
            return null;
        return method.Name switch
        {
            "get_IsX86_64" => architecture == Architecture.X86_64,
            "get_IsAArch64" => architecture == Architecture.AArch64,
            "get_IsRiscV64" => architecture == Architecture.RiscV64,
            _ => null,
        };
    }

    /// <summary>System.Object.MemberwiseClone(), which the runtime's Objects.Clone does.</summary>
    public static bool IsMemberwiseClone(MethodDesc method) =>
        method.IsIntrinsic && method.Name == "MemberwiseClone" && method.OwningType is { Namespace: "System", Name: "Object" };

    /// <summary>System.Activator.CreateInstance&lt;T&gt;(): C#'s new T().</summary>
    public static bool IsCreateInstance(MethodDesc method) =>
        method.IsIntrinsic && method.Name == "CreateInstance" && method.Instantiation.Length == 1 && method.OwningType.ToString() == "System.Activator";

    /// <summary>
    /// What CreateInstance&lt;T&gt; makes: T, and the constructor it runs (null for a value type
    /// without one, which is just zero).
    /// </summary>
    public static (MetadataType Type, MethodDesc? Constructor) CreatedInstance(MethodDesc createInstance, MethodDesc caller)
    {
        var type = createInstance.Instantiation[0];
        if (type is MetadataType { IsValueType: true } valueType)
            return (valueType, valueType.DefaultConstructor);
        if (type is MetadataType { IsAbstract: false } referenceType)
        {
            return (referenceType, referenceType.DefaultConstructor
                ?? throw new CompilationException($"{caller} creates a new {type}, which has no constructor without parameters"));
        }
        throw new CompilationException($"{caller} creates a new {type}, which can't have instances of its own");
    }

}

internal sealed partial class MethodCompiler
{
    /// <summary>Emits a call to an intrinsic as the code it stands for.</summary>
    private void CallIntrinsic(MethodDesc target)
    {
        if (Intrinsics.ArchitectureConstant(target, _generator.Target.Architecture) is { } value)
        {
            Push(ConstantInt.Get(LLVMType.I32, value ? 1 : 0), StackKind.Int32);
            return;
        }
        if (target.OwningType.ToString() == "System.Threading.Volatile")
        {
            CallVolatile(target);
            return;
        }
        if (target.OwningType.ToString() == "System.Environment" && target.Name == "FailFast")
        {
            Pop(); // the message: nowhere to show it yet
            _builder.Call(_generator.GetIntrinsic("llvm.trap", new FunctionType(LLVMType.Void, [])), []);
            return;
        }
        if (target.OwningType.ToString() == "System.Runtime.CompilerServices.Unsafe" && target.Name == "AsPointer")
        {
            Push(Address(Pop()), StackKind.Ref);
            return;
        }
        if (Intrinsics.IsMemberwiseClone(target))
        {
            var instance = Pop();
            var clone = _generator.GetFunction(_generator.Runtime.Clone($"MemberwiseClone in {_method}"));
            var copy = EmitCall(clone, [instance.Value]);
            _nonNull.Add(copy);
            Push(copy, StackKind.Ref);
            return;
        }
        if (CallLibraryIntrinsic(target))
            return;
        if (target.OwningType.ToString() == "Csos.Runtime.GC" && target.Name == "SpillRegisters")
        {
            // Saves every register calls preserve on this function's stack frame, as GCC's
            // __builtin_unwind_init does: the collector then finds references in them there.
            _builder.Call(_generator.GetIntrinsic("llvm.eh.unwind.init", new FunctionType(LLVMType.Void, [])), []);
            return;
        }
        if (target.OwningType.ToString() == "Csos.Runtime.GC" && target.Name == "GetStaticRoots")
        {
            Push(_builder.Call(_generator.GetStaticRootsFunction(), []), StackKind.Ref);
            return;
        }
        if (Intrinsics.IsCreateInstance(target))
        {
            var (created, constructor) = Intrinsics.CreatedInstance(target, _method);
            if (constructor != null)
                NewObject(constructor);
            else if (_types.IsStruct(created))
                _stack.Add(new StackValue(ZeroedTemporary(created), StackKind.ValueType, created));
            else
                _stack.Add(ToStack(new ConstantZero(_types.Storage(created)), created));
            return;
        }
        if (!target.IsInlineAssembly)
            throw new CompilationException($"{target} is marked [Intrinsic], but csosc doesn't know it");
        var architecture = _generator.Target.Architecture;
        if (target.InlineAssemblies.FirstOrDefault(a => a.Architecture == architecture) is not { } assembly)
            throw new CompilationException(
                $"{_method} uses {target}, which is {string.Join(" and ", target.InlineAssemblies.Select(a => a.Architecture))} only, " +
                $"compiling for {architecture} (check Csos.Hardware.Arch first: the branch not taken isn't compiled)");

        var argumentTypes = target.ArgumentTypes;
        var arguments = new Value[argumentTypes.Length];
        for (int i = arguments.Length - 1; i >= 0; i--)
            arguments[i] = Coerce(Pop(), _types.Storage(argumentTypes[i]));
        var returnType = target.Signature.ReturnType;
        var type = new FunctionType(_types.Storage(returnType), [.. arguments.Select(a => a.Type)]);
        var call = _builder.Call(type, new InlineAsm(type, assembly.Assembly, assembly.Constraints, hasSideEffects: true), [.. arguments]);
        if (call.Type is not VoidType)
            _stack.Add(ToStack(call, returnType));
    }

    /// <summary>Volatile.Read(ref x) and Volatile.Write(ref x, value): a volatile load or store.</summary>
    private void CallVolatile(MethodDesc target)
    {
        var parameters = target.Signature.ParameterTypes;
        if (target.Name == "Read" && parameters.Length == 1)
        {
            var type = target.Signature.ReturnType;
            var address = Address(Pop());
            _stack.Add(ToStack(_builder.Load(_types.Storage(type), address, isVolatile: true), type));
        }
        else if (target.Name == "Write" && parameters.Length == 2)
        {
            var value = Pop();
            var address = Address(Pop());
            _builder.Store(Coerce(value, _types.Storage(parameters[1])), address, isVolatile: true);
        }
        else
        {
            throw new CompilationException($"{target} is marked [Intrinsic], but csosc doesn't know it");
        }
    }
}
