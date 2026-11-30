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

    // Switch to the kernel's own stack, in its image: Limine's is in memory the kernel will
    // reclaim, and the garbage collector needs to know where the stack ends. The System V ABI
    // wants it 16-byte aligned at a call.
    lea boot_stack_top(%rip), %rsp
    xor %ebp, %ebp
    lea kernel_image(%rip), %rdi
    call Csos.Kernel.Program.Main

    // Main doesn't return; if it did, stop here.
1:  cli
    hlt
    jmp 1b
    .cfi_endproc
    .size _start, . - _start

// What Main gets: where the kernel's sections and stack are (Csos.Kernel.Boot.KernelImage).
// The section symbols come from linker.ld.
    .section .rodata
    .balign 8
kernel_image:
    .quad __kernel_start, __text_end
    .quad __rodata_start, __rodata_end
    .quad __data_start, __kernel_end
    .quad boot_stack_bottom, boot_stack_top

// The kernel leaves the stack's lowest page unmapped, as a guard: overflowing the stack faults
// there rather than overwriting what's below it.
    .section .bss
    .balign 4096
boot_stack_bottom:
    .skip 256 * 1024
boot_stack_top:
