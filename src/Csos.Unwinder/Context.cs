using Csos.Hardware;

namespace Csos.Unwinder;

#pragma warning disable CS0626 // extern without DllImport: csosc emits these inline

/// <summary>
/// Saving and restoring a function's registers, in the register array's slots (Registers):
/// each slot's offset is its number times 8. On x86-64, rax 0, rdx 8, rbx 24, rbp 48, rsp 56,
/// r12 to r15 96 to 120, and the return address 128. On AArch64, x0 0, x1 8, x19 to x28 152 to
/// 224, x29 232, x30 240, sp 248, and d8 to d15 256 to 312. On RISC-V, ra 8, sp 16, s0 and s1 64
/// and 72, a0 and a1 80 and 88, s2 to s11 144 to 216, fs0 and fs1 256 and 264, and fs2 to fs11 272
/// to 344.
/// </summary>
internal static unsafe class Context
{
    /// <summary>
    /// Saves the registers calls preserve (on x86-64 rbx, rbp, rsp, r12 to r15; on AArch64 x19 to
    /// x29, sp, d8 to d15; on RISC-V sp, s0 to s11, fs0 to fs11) and the address just after this instruction, in the return address's
    /// slot (Registers.ReturnAddress): the calling function's state at this point.
    /// </summary>
    [InlineAssembly(Architecture.X86_64,
        "movq %rbx, 24($0)\n\tmovq %rbp, 48($0)\n\tmovq %rsp, 56($0)\n\t" +
        "movq %r12, 96($0)\n\tmovq %r13, 104($0)\n\tmovq %r14, 112($0)\n\tmovq %r15, 120($0)\n\t" +
        "leaq 1f(%rip), %rax\n\tmovq %rax, 128($0)\n1:",
        "r,~{rax},~{memory}")]
    [InlineAssembly(Architecture.AArch64,
        "stp x19, x20, [$0, #152]\n\tstp x21, x22, [$0, #168]\n\tstp x23, x24, [$0, #184]\n\t" +
        "stp x25, x26, [$0, #200]\n\tstp x27, x28, [$0, #216]\n\tstr x29, [$0, #232]\n\t" +
        "mov x9, sp\n\tstr x9, [$0, #248]\n\t" +
        "stp d8, d9, [$0, #256]\n\tstp d10, d11, [$0, #272]\n\tstp d12, d13, [$0, #288]\n\tstp d14, d15, [$0, #304]\n\t" +
        "adr x9, 1f\n\tstr x9, [$0, #240]\n1:",
        "r,~{x9},~{memory}")]
    [InlineAssembly(Architecture.RiscV64,
        "sd s0, 64($0)\n\tsd s1, 72($0)\n\tsd s2, 144($0)\n\tsd s3, 152($0)\n\tsd s4, 160($0)\n\tsd s5, 168($0)\n\t" +
        "sd s6, 176($0)\n\tsd s7, 184($0)\n\tsd s8, 192($0)\n\tsd s9, 200($0)\n\tsd s10, 208($0)\n\tsd s11, 216($0)\n\t" +
        "sd sp, 16($0)\n\t" +
        "fsd fs0, 256($0)\n\tfsd fs1, 264($0)\n\tfsd fs2, 272($0)\n\tfsd fs3, 280($0)\n\tfsd fs4, 288($0)\n\tfsd fs5, 296($0)\n\t" +
        "fsd fs6, 304($0)\n\tfsd fs7, 312($0)\n\tfsd fs8, 320($0)\n\tfsd fs9, 328($0)\n\tfsd fs10, 336($0)\n\tfsd fs11, 344($0)\n\t" +
        "lla t0, 1f\n\tsd t0, 8($0)\n1:",
        "r,~{x5},~{memory}")]
    public static extern void Save(ulong* registers);

    /// <summary>
    /// Loads the two registers a landing pad gets the exception in (rax and rdx; x0 and x1; a0 and a1), the
    /// registers calls preserve and the stack pointer from the array, then jumps to the address in
    /// the return address's slot. Doesn't return. It loads the stack pointer last but one: once it
    /// moves up, an interrupt could overwrite the array, which is below it. (On x86-64 it jumps
    /// through rcx; on AArch64 through x30, and on RISC-V through ra, which a call has just written anyway.)
    /// </summary>
    [InlineAssembly(Architecture.X86_64,
        "movq 0($0), %rax\n\tmovq 8($0), %rdx\n\tmovq 24($0), %rbx\n\tmovq 48($0), %rbp\n\t" +
        "movq 96($0), %r12\n\tmovq 104($0), %r13\n\tmovq 112($0), %r14\n\tmovq 120($0), %r15\n\t" +
        "movq 128($0), %rcx\n\tmovq 56($0), %rsp\n\tjmpq *%rcx",
        "{rdi},~{memory}")]
    [InlineAssembly(Architecture.AArch64,
        "ldp x0, x1, [$0, #0]\n\t" +
        "ldp x19, x20, [$0, #152]\n\tldp x21, x22, [$0, #168]\n\tldp x23, x24, [$0, #184]\n\t" +
        "ldp x25, x26, [$0, #200]\n\tldp x27, x28, [$0, #216]\n\tldp x29, x30, [$0, #232]\n\t" +
        "ldp d8, d9, [$0, #256]\n\tldp d10, d11, [$0, #272]\n\tldp d12, d13, [$0, #288]\n\tldp d14, d15, [$0, #304]\n\t" +
        "ldr x16, [$0, #248]\n\tmov sp, x16\n\tbr x30",
        "{x17},~{memory}")]
    [InlineAssembly(Architecture.RiscV64,
        "ld a0, 80($0)\n\tld a1, 88($0)\n\t" +
        "ld s0, 64($0)\n\tld s1, 72($0)\n\tld s2, 144($0)\n\tld s3, 152($0)\n\tld s4, 160($0)\n\tld s5, 168($0)\n\t" +
        "ld s6, 176($0)\n\tld s7, 184($0)\n\tld s8, 192($0)\n\tld s9, 200($0)\n\tld s10, 208($0)\n\tld s11, 216($0)\n\t" +
        "fld fs0, 256($0)\n\tfld fs1, 264($0)\n\tfld fs2, 272($0)\n\tfld fs3, 280($0)\n\tfld fs4, 288($0)\n\tfld fs5, 296($0)\n\t" +
        "fld fs6, 304($0)\n\tfld fs7, 312($0)\n\tfld fs8, 320($0)\n\tfld fs9, 328($0)\n\tfld fs10, 336($0)\n\tfld fs11, 344($0)\n\t" +
        "ld ra, 8($0)\n\tld sp, 16($0)\n\tjr ra",
        "{x6},~{memory}")]
    public static extern void Resume(ulong* registers);
}
