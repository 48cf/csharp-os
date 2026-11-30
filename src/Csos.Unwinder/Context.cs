using Csos.Hardware;

namespace Csos.Unwinder;

#pragma warning disable CS0626 // extern without DllImport: csosc emits these inline

/// <summary>
/// Saving and restoring a function's registers. The registers are an array indexed by DWARF
/// register number: rax 0, rdx 1, rcx 2, rbx 3, rsi 4, rdi 5, rbp 6, rsp 7, r8 to r15 8 to 15,
/// and 16 for the return address (where the code is). The offsets below are those numbers times 8.
/// </summary>
internal static unsafe class Context
{
    /// <summary>
    /// Saves the registers calls preserve (rbx, rbp, rsp, r12 to r15) and the address just after
    /// this instruction, as 16: the calling function's state at this point.
    /// </summary>
    [InlineAssembly(Architecture.X86_64,
        "movq %rbx, 24($0)\n\tmovq %rbp, 48($0)\n\tmovq %rsp, 56($0)\n\t" +
        "movq %r12, 96($0)\n\tmovq %r13, 104($0)\n\tmovq %r14, 112($0)\n\tmovq %r15, 120($0)\n\t" +
        "leaq 1f(%rip), %rax\n\tmovq %rax, 128($0)\n1:",
        "r,~{rax},~{memory}")]
    public static extern void Save(ulong* registers);

    /// <summary>
    /// Loads rax, rdx, the registers calls preserve and rsp from the array, then jumps to the
    /// address at 16. Doesn't return. It loads rsp last but one, and jumps through rcx: once rsp
    /// moves up, an interrupt could overwrite the array, which is below it.
    /// </summary>
    [InlineAssembly(Architecture.X86_64,
        "movq 0($0), %rax\n\tmovq 8($0), %rdx\n\tmovq 24($0), %rbx\n\tmovq 48($0), %rbp\n\t" +
        "movq 96($0), %r12\n\tmovq 104($0), %r13\n\tmovq 112($0), %r14\n\tmovq 120($0), %r15\n\t" +
        "movq 128($0), %rcx\n\tmovq 56($0), %rsp\n\tjmpq *%rcx",
        "{rdi},~{memory}")]
    public static extern void Resume(ulong* registers);
}
