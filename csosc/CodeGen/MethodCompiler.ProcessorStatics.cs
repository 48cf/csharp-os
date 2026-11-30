using Csosc.LLVM;
using Csosc.TypeSystem;
using LLVMType = Csosc.LLVM.LLVMType;
using PointerType = Csosc.LLVM.PointerType;

namespace Csosc.CodeGen;

/// <summary>
/// Processor statics ([Csos.Hardware.ProcessorStatic] fields): each read or write is one
/// instruction relative to the register that points at the processor's block (GS's base on x86-64,
/// x18 on AArch64, tp on RISC-V). It's inline assembly, so LLVM can't split it into two (copying
/// the register first, say), which code moved to another processor in between would see the
/// wrong block through. And it has side effects, and clobbers memory: as with a volatile access,
/// LLVM may not merge it with another, or move memory accesses across it.
/// </summary>
internal sealed partial class MethodCompiler
{
    // The addresses ldsflda gave of processor statics: which field each is (ProcessorStatics.On needs it).
    private readonly Dictionary<Value, FieldDesc> _processorStaticAddresses = [];

    /// <summary>ldsfld of a processor static: its value in this processor's block.</summary>
    private void LoadProcessorStatic(FieldDesc field)
    {
        var type = _types.Storage(field.FieldType);
        _stack.Add(ToStack(ProcessorStaticLoad(type, _generator.ProcessorStatics.OffsetOf(field)), field.FieldType));
    }

    /// <summary>stsfld of a processor static: the value, into this processor's block.</summary>
    private void StoreProcessorStatic(FieldDesc field)
    {
        RejectInitializer(field);
        var value = Coerce(Pop(), _types.Storage(field.FieldType));
        int offset = _generator.ProcessorStatics.OffsetOf(field);
        var (assembly, constraint) = ProcessorStaticAccess(value.Type, offset, store: true);
        var type = new FunctionType(LLVMType.Void, [value.Type]);
        _builder.Call(type, new InlineAsm(type, assembly, constraint, hasSideEffects: true), [value]);
    }

    /// <summary>
    /// ldsflda of a processor static: its address in this processor's block, from the block's own
    /// address in its first word. Only good while the code stays on the processor.
    /// </summary>
    private void ProcessorStaticAddress(FieldDesc field)
    {
        RejectInitializer(field);
        var block = ProcessorStaticLoad(LLVMType.Ptr, ProcessorStaticLayout.SelfOffset);
        int offset = _generator.ProcessorStatics.OffsetOf(field);
        var address = _builder.GetElementPtr(LLVMType.I8, block, [ConstantInt.Get(_types.NativeInt, offset)]);
        _processorStaticAddresses[address] = field;
        Push(address, StackKind.Ref);
    }

    /// <summary>A processor static's type's static constructor (its initializer) would only set the copy of the processor that ran it.</summary>
    private void RejectInitializer(FieldDesc field)
    {
        if (_method.IsStaticConstructor && _method.OwningType == field.OwningType)
            throw new CompilationException($"{field} is [ProcessorStatic], so it can't have an initializer: every processor's copy starts zeroed");
    }

    private Value ProcessorStaticLoad(LLVMType type, int offset)
    {
        var (assembly, constraint) = ProcessorStaticAccess(type, offset, store: false);
        var function = new FunctionType(type, []);
        return _builder.Call(function, new InlineAsm(function, assembly, constraint, hasSideEffects: true), []);
    }

    /// <summary>The one instruction that loads or stores a value of the type at the offset in the processor's block, and its constraints.</summary>
    private (string Assembly, string Constraints) ProcessorStaticAccess(LLVMType type, int offset, bool store)
    {
        bool floating = type is FloatingPointType;
        int bits = type switch
        {
            IntegerType integer => integer.Bits,
            FloatingPointType f => f.Bits,
            PointerType => _types.PointerSize * 8,
            _ => throw new InvalidOperationException($"a processor static of a {type}"),
        };
        string mnemonic, operand, register;
        switch (_generator.Target.Architecture)
        {
            case Architecture.X86_64:
                mnemonic = floating ? (bits == 32 ? "movss" : "movsd") : bits switch { 8 => "movb", 16 => "movw", 32 => "movl", _ => "movq" };
                register = floating ? "x" : "r";
                string memory = $"%gs:{offset}";
                return store
                    ? ($"{mnemonic} $0, {memory}", $"{register},~{{memory}}")
                    : ($"{mnemonic} {memory}, $0", $"={register},~{{memory}}");
            case Architecture.AArch64:
                (mnemonic, operand) = floating
                    ? ("", bits == 32 ? "${0:s}" : "${0:d}")
                    : (bits switch { 8 => "b", 16 => "h", _ => "" }, bits == 64 ? "$0" : "${0:w}");
                register = floating ? "w" : "r";
                return store
                    ? ($"str{mnemonic} {operand}, [x18, #{offset}]", $"{register},~{{memory}}")
                    : ($"ldr{mnemonic} {operand}, [x18, #{offset}]", $"={register},~{{memory}}");
            case Architecture.RiscV64:
                char size = bits switch { 8 => 'b', 16 => 'h', 32 => 'w', _ => 'd' };
                register = floating ? "f" : "r";
                mnemonic = floating
                    ? (store ? "fs" : "fl") + size
                    : store ? $"s{size}" : bits switch { 64 => "ld", 32 => "lw", _ => $"l{size}u" };
                return store
                    ? ($"{mnemonic} $0, {offset}(tp)", $"{register},~{{memory}}")
                    : ($"{mnemonic} $0, {offset}(tp)", $"={register},~{{memory}}");
            default:
                throw new CompilationException($"processor statics on {_generator.Target.Architecture}");
        }
    }

    /// <summary>
    /// Csos.Runtime.ProcessorStatics' intrinsics: the block's size, the first processor's block,
    /// the offsets of the references in it; and On(block, ref field), the field's copy in the
    /// block: the block's address plus the field's offset, which csosc knows (so the argument
    /// must be the field itself, ref s_field, not some other reference).
    /// </summary>
    private void CallProcessorStaticsIntrinsic(MethodDesc target)
    {
        if (target.Name == "On")
        {
            var reference = Pop();
            var block = Pop();
            if (!_processorStaticAddresses.TryGetValue(reference.Value, out var field))
                throw new CompilationException(
                    $"{_method} calls ProcessorStatics.On with a reference that isn't to a [ProcessorStatic] field itself (ref s_field): " +
                    "only for one of those does csosc know where it is in another processor's block");
            int offset = _generator.ProcessorStatics.OffsetOf(field);
            Push(_builder.GetElementPtr(LLVMType.I8, Coerce(block, LLVMType.Ptr), [ConstantInt.Get(_types.NativeInt, offset)]), StackKind.Ref);
            return;
        }
        Value value = target.Name switch
        {
            "GetSize" => ConstantInt.Get(_types.NativeInt, _generator.ProcessorStatics.Size),
            "GetBootBlock" => _generator.BootBlock,
            "GetReferenceOffsets" => _generator.ProcessorStaticReferences,
            _ => throw new CompilationException($"{target} is marked [Intrinsic], but csosc doesn't know it"),
        };
        _stack.Add(ToStack(value, target.Signature.ReturnType));
    }
}
