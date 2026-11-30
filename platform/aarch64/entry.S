// The kernel's first instructions. Limine jumps here (the ELF entry point) at EL1, with the MMU
// on, interrupts masked and a stack. Compiled C# uses the FP/SIMD registers freely (LLVM copies
// structs with them), so let EL1 use them (CPACR_EL1.FPEN) before calling into it.

    .section .text
    .global _start
    .type _start, @function
_start:
    .cfi_startproc
    // The stack starts here: no return address, so unwinding stops at this frame.
    .cfi_undefined x30

    mrs x0, cpacr_el1
    orr x0, x0, #(3 << 20)
    msr cpacr_el1, x0
    isb

    // The kernel runs on SP_EL0, so exceptions switch to SP_EL1: the exception stack, which is
    // good even when the kernel's own stack isn't (vectors.S). Set SP_EL1 first (with SPSel
    // 1, sp is SP_EL1), then switch to SP_EL0 for good.
    msr spsel, #1
    adrp x0, exception_stack_top
    add x0, x0, :lo12:exception_stack_top
    mov sp, x0
    msr spsel, #0

    // Switch to the kernel's own stack, in its image: Limine's is in memory the kernel will
    // reclaim, and the garbage collector needs to know where the stack ends. AAPCS64 wants it
    // 16-byte aligned always.
    adrp x0, boot_stack_top
    add x0, x0, :lo12:boot_stack_top
    mov sp, x0
    mov x29, xzr
    mov x30, xzr
    adrp x0, kernel_image
    add x0, x0, :lo12:kernel_image
    bl Csos.Kernel.Program.Main

    // Main doesn't return; if it did, stop here.
1:  msr daifset, #3
    wfi
    b 1b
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

// What exceptions run on (SP_EL1). They mustn't allocate, so they don't need much.
    .balign 4096
exception_stack_bottom:
    .skip 32 * 1024
exception_stack_top:
