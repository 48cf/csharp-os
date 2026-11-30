using System.Runtime.InteropServices;
using Csos.Hardware;
using Csos.Hardware.RiscV;
using Csos.Kernel.Boot;
using static Csos.Hardware.Architecture;
using Arm64Registers = Csos.Hardware.Arm64.SystemRegisters;
using X64Registers = Csos.Hardware.X64.SystemRegisters;

namespace Csos.Kernel;

#pragma warning disable CS0626 // extern without DllImport: csosc emits these inline

internal static unsafe partial class Program
{
    /// <summary>What Start passes Main: where the kernel's sections and stack are.</summary>
    private static KernelImage s_image;

    /// <summary>
    /// The kernel's first instructions: Limine jumps here (the ELF entry point) with paging on,
    /// interrupts off and a stack, but with floating point off. Compiled C# uses the FP/SIMD
    /// registers freely (LLVM copies structs with them), so this turns them on, and is compiled
    /// without them until then: on x86-64 and AArch64, where LLVM would use them for integers too.
    /// RISC-V's backend only uses its F and D registers for floats, which this has none of (and
    /// "-f,-d" would take the lp64d ABI's D extension from under it).
    /// </summary>
    /// <remarks>
    /// Then it switches to the kernel's own stack, in its image (Limine's is in memory the
    /// kernel will reclaim, and the garbage collector needs to know where the stack ends), and
    /// jumps to Main with no return address, so unwinding stops there. Main doesn't return.
    /// </remarks>
    [UnmanagedCallersOnly(EntryPoint = "_start")]
    [TargetFeatures(X86_64, "-mmx,-sse,-sse2")]
    [TargetFeatures(AArch64, "-neon,-fp-armv8")]
    private static void Start()
    {
        EnableFloatingPoint();
        ulong trapStackTop = Arch.IsAArch64 ? (ulong)(delegate*<void>)&ExceptionStackTop
            : Arch.IsRiscV64 ? (ulong)(delegate*<void>)&TrapStackTop
            : 0;

        s_image.TextStart = (ulong)(delegate*<void>)&KernelStart;
        s_image.TextEnd = (ulong)(delegate*<void>)&TextEnd;
        s_image.RodataStart = (ulong)(delegate*<void>)&RodataStart;
        s_image.RodataEnd = (ulong)(delegate*<void>)&RodataEnd;
        s_image.DataStart = (ulong)(delegate*<void>)&DataStart;
        s_image.DataEnd = (ulong)(delegate*<void>)&KernelEnd;
        s_image.StackBottom = (ulong)(delegate*<void>)&BootStackBottom;
        s_image.StackTop = (ulong)(delegate*<void>)&BootStackTop;
        fixed (KernelImage* image = &s_image)
            SwitchStacksAndJump(trapStackTop, s_image.StackTop, (void*)(delegate* unmanaged<KernelImage*, void>)&Main, image);

        // Main doesn't return; if it did, stop here.
        while (true)
        {
            Cpu.DisableInterrupts();
            Cpu.Halt();
        }
    }

    /// <summary>
    /// Lets this processor use its FP/SIMD registers, which compiled C# uses freely: for Start,
    /// and the entry point of each other processor, which are compiled without them (as this is).
    /// </summary>
    [TargetFeatures(X86_64, "-mmx,-sse,-sse2")]
    [TargetFeatures(AArch64, "-neon,-fp-armv8")]
    internal static void EnableFloatingPoint()
    {
        if (Arch.IsX86_64)
        {
            // CR0: clear EM (no x87 emulation), set MP (monitor coprocessor). CR4: set OSFXSR
            // (SSE, fxsave and fxrstor) and OSXMMEXCPT (SIMD floating point exceptions).
            X64Registers.WriteCr0((X64Registers.ReadCr0() & ~(1UL << 2)) | (1UL << 1));
            X64Registers.WriteCr4(X64Registers.ReadCr4() | (1UL << 9) | (1UL << 10));
        }
        else if (Arch.IsAArch64)
        {
            // CPACR_EL1.FPEN: FP/SIMD doesn't trap at EL1.
            Arm64Registers.WriteCpacr(Arm64Registers.ReadCpacr() | (3UL << 20));
        }
        else
        {
            // sstatus.FS: Initial, so the FP registers can be used.
            Supervisor.SetStatus(1UL << 13);
        }
    }

    /// <summary>
    /// Sets the stack traps switch to, on AArch64 (SP_EL1, where the kernel runs on SP_EL0) and
    /// RISC-V (sscratch; x86-64 has none, so ignores it), switches to the stack, and jumps to
    /// the function with the argument, as if called from nowhere: its return address is 0 (as
    /// is its caller's frame pointer). The stack is 16-byte aligned, as each ABI wants it at a call.
    /// </summary>
    [InlineAssembly(X86_64, "movq $1, %rsp\n\txorl %ebp, %ebp\n\tpushq $$0\n\tjmpq *$2", "r,r,r,{rdi},~{rbp},~{memory}")]
    [InlineAssembly(AArch64,
        "msr spsel, #1\n\tmov sp, $0\n\tmsr spsel, #0\n\tmov sp, $1\n\tmov x29, xzr\n\tmov x30, xzr\n\tbr $2",
        "r,r,r,{x0},~{x29},~{x30},~{memory}")]
    [InlineAssembly(RiscV64, "csrw sscratch, $0\n\tmv sp, $1\n\tli s0, 0\n\tli ra, 0\n\tjr $2", "r,r,r,{x10},~{x1},~{x8},~{memory}")]
    internal static extern void SwitchStacksAndJump(ulong trapStackTop, ulong stackTop, void* function, void* argument);

    // The linker script's symbols. C# can't declare an external variable, so each is declared as
    // a function, whose address is the symbol's.
    [DllImport("*", EntryPoint = "__kernel_start")] private static extern void KernelStart();
    [DllImport("*", EntryPoint = "__text_end")] private static extern void TextEnd();
    [DllImport("*", EntryPoint = "__rodata_start")] private static extern void RodataStart();
    [DllImport("*", EntryPoint = "__rodata_end")] private static extern void RodataEnd();
    [DllImport("*", EntryPoint = "__data_start")] private static extern void DataStart();
    [DllImport("*", EntryPoint = "__kernel_end")] private static extern void KernelEnd();
    [DllImport("*", EntryPoint = "__boot_stack_bottom")] private static extern void BootStackBottom();
    [DllImport("*", EntryPoint = "__boot_stack_top")] private static extern void BootStackTop();
    [DllImport("*", EntryPoint = "__exception_stack_top")] private static extern void ExceptionStackTop();
    [DllImport("*", EntryPoint = "__trap_stack_top")] private static extern void TrapStackTop();
}
