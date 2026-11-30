using Csosc.LLVM;
using Csosc.TypeSystem;
using LLVMType = Csosc.LLVM.LLVMType;

namespace Csosc.CodeGen;

/// <summary>The [Intrinsic] methods csosc knows, and what they compile to.</summary>
internal static class Intrinsics
{
    /// <summary>An instruction as LLVM inline assembly (AT&amp;T syntax; $0, $1, ... are the operands).</summary>
    public sealed record Assembly(string Asm, string Constraints, Architecture Architecture);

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

    /// <summary>The instruction an intrinsic is, by its type and name (Csos.Hardware.X64.Port.In8, ...).</summary>
    public static Assembly? AssemblyFor(MethodDesc method) => $"{method.OwningType}.{method.Name}" switch
    {
        // Constraints list outputs, then inputs in the method's parameter order (Out8(port, value):
        // $0 is the port). ~{memory}: the compiler mustn't move memory accesses across them
        // (memory-mapped and port I/O are often ordered with respect to each other).
        "Csos.Hardware.X64.Port.In8" => X64("inb $1, $0", "={al},{dx},~{memory}"),
        "Csos.Hardware.X64.Port.In16" => X64("inw $1, $0", "={ax},{dx},~{memory}"),
        "Csos.Hardware.X64.Port.In32" => X64("inl $1, $0", "={eax},{dx},~{memory}"),
        "Csos.Hardware.X64.Port.Out8" => X64("outb $1, $0", "{dx},{al},~{memory}"),
        "Csos.Hardware.X64.Port.Out16" => X64("outw $1, $0", "{dx},{ax},~{memory}"),
        "Csos.Hardware.X64.Port.Out32" => X64("outl $1, $0", "{dx},{eax},~{memory}"),
        "Csos.Hardware.X64.Cpu.Halt" => X64("hlt", "~{memory}"),
        "Csos.Hardware.X64.Cpu.DisableInterrupts" => X64("cli", "~{memory}"),
        "Csos.Hardware.X64.Cpu.EnableInterrupts" => X64("sti", "~{memory}"),
        "Csos.Hardware.X64.Cpu.Pause" => X64("pause", ""),
        "Csos.Hardware.X64.Cpu.ReadCr0" => X64("mov %cr0, $0", "=r,~{memory}"),
        "Csos.Hardware.X64.Cpu.ReadCr2" => X64("mov %cr2, $0", "=r,~{memory}"),
        "Csos.Hardware.X64.Cpu.ReadCr3" => X64("mov %cr3, $0", "=r,~{memory}"),
        "Csos.Hardware.X64.Cpu.ReadCr4" => X64("mov %cr4, $0", "=r,~{memory}"),
        "Csos.Hardware.X64.Cpu.WriteCr0" => X64("mov $0, %cr0", "r,~{memory}"),
        "Csos.Hardware.X64.Cpu.WriteCr3" => X64("mov $0, %cr3", "r,~{memory}"),
        "Csos.Hardware.X64.Cpu.WriteCr4" => X64("mov $0, %cr4", "r,~{memory}"),
        // rdmsr and wrmsr take the value in edx:eax ($$ is a literal $).
        "Csos.Hardware.X64.Cpu.ReadMsr" => X64("rdmsr\n\tshlq $$32, %rdx\n\torq %rdx, %rax", "={rax},{ecx},~{rdx},~{memory}"),
        "Csos.Hardware.X64.Cpu.WriteMsr" => X64("movq %rax, %rdx\n\tshrq $$32, %rdx\n\twrmsr", "{ecx},{rax},~{rdx},~{memory}"),
        "Csos.Hardware.X64.Cpu.InvalidatePage" => X64("invlpg ($0)", "r,~{memory}"),
        "Csos.Hardware.X64.Cpu.LoadIdt" => X64("lidt ($0)", "r,~{memory}"),
        "Csos.Hardware.X64.Cpu.LoadTaskRegister" => X64("ltr $0", "r,~{memory}"),
        "Csos.Hardware.X64.Cpu.Breakpoint" => X64("int3", "~{memory}"),
        "Csos.Hardware.X64.Cpu.ReadFlags" => X64("pushfq\n\tpopq $0", "=r,~{memory}"),
        // The offsets are DWARF register numbers times 8 (rbx 3, rbp 6, rsp 7, r12 12, ..., the
        // return address 16). Resume loads rsp last but one, and jumps through rcx: once rsp
        // moves up, an interrupt could overwrite the array, which is below it.
        "Csos.Hardware.X64.Context.Save" => X64(
            "movq %rbx, 24($0)\n\tmovq %rbp, 48($0)\n\tmovq %rsp, 56($0)\n\t" +
            "movq %r12, 96($0)\n\tmovq %r13, 104($0)\n\tmovq %r14, 112($0)\n\tmovq %r15, 120($0)\n\t" +
            "leaq 1f(%rip), %rax\n\tmovq %rax, 128($0)\n1:",
            "r,~{rax},~{memory}"),
        "Csos.Hardware.X64.Context.Resume" => X64(
            "movq 0($0), %rax\n\tmovq 8($0), %rdx\n\tmovq 24($0), %rbx\n\tmovq 48($0), %rbp\n\t" +
            "movq 96($0), %r12\n\tmovq 104($0), %r13\n\tmovq 112($0), %r14\n\tmovq 120($0), %r15\n\t" +
            "movq 128($0), %rcx\n\tmovq 56($0), %rsp\n\tjmpq *%rcx",
            "{rdi},~{memory}"),
        _ => null,
    };

    private static Assembly X64(string asm, string constraints) => new(asm, constraints, Architecture.X86_64);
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
        if (Intrinsics.AssemblyFor(target) is not { } assembly)
            throw new CompilationException($"{target} is marked [Intrinsic], but csosc doesn't know it");
        if (assembly.Architecture != _generator.Target.Architecture)
            throw new CompilationException(
                $"{_method} uses {target}, which is {assembly.Architecture} only, compiling for {_generator.Target.Architecture} " +
                "(check Csos.Hardware.Arch first: the branch not taken isn't compiled)");

        var argumentTypes = target.ArgumentTypes;
        var arguments = new Value[argumentTypes.Length];
        for (int i = arguments.Length - 1; i >= 0; i--)
            arguments[i] = Coerce(Pop(), _types.Storage(argumentTypes[i]));
        var returnType = target.Signature.ReturnType;
        var type = new FunctionType(_types.Storage(returnType), [.. arguments.Select(a => a.Type)]);
        var call = _builder.Call(type, new InlineAsm(type, assembly.Asm, assembly.Constraints, hasSideEffects: true), [.. arguments]);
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
