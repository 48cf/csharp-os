// The kernel's first instructions. Limine jumps here (the ELF entry point) in 64-bit mode with
// paging on, interrupts off and a stack, but with SSE off: the protocol's ABI has no floating
// point. Compiled C# uses SSE registers freely (LLVM copies structs with them), so turn it on
// before calling into it.

    .section .text
    .global _start
    .type _start, @function
_start:
    .cfi_startproc
    // The stack starts here: no return address, so unwinding stops at this frame.
    .cfi_undefined rip

    // CR0: clear EM (no x87 emulation), set MP (monitor coprocessor).
    mov %cr0, %rax
    and $~(1 << 2), %rax
    or $(1 << 1), %rax
    mov %rax, %cr0
    // CR4: set OSFXSR (SSE, fxsave and fxrstor) and OSXMMEXCPT (SIMD floating point exceptions).
    mov %cr4, %rax
    or $(1 << 9 | 1 << 10), %rax
    mov %rax, %cr4

    // The System V ABI wants the stack 16-byte aligned at a call.
    and $~0xf, %rsp
    xor %ebp, %ebp
    call Csos.Kernel.Program.Main

    // Main doesn't return; if it did, stop here.
1:  cli
    hlt
    jmp 1b
    .cfi_endproc
    .size _start, . - _start
