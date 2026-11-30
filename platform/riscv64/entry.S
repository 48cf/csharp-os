// The kernel's first instructions. Limine jumps here (the ELF entry point) in S-mode, with paging
// on, interrupts off (sstatus.SIE, sie) and a stack, but with the FP unit off (sstatus.FS 0).
// Compiled C# uses the FP registers (they pass and hold floats), so turn it on before calling
// into it.

    .section .text
    .global _start
    .type _start, @function
_start:
    .cfi_startproc
    // The stack starts here: no return address, so unwinding stops at this frame.
    .cfi_undefined ra

    // sstatus.FS (bits 13 and 14): Initial, so the FP registers can be used.
    li t0, 1 << 13
    csrs sstatus, t0

    // sscratch: where traps switch their stack to (traps.S), good even when the kernel's own
    // stack isn't.
    la t0, trap_stack_top
    csrw sscratch, t0

    // Switch to the kernel's own stack, in its image: Limine's is in memory the kernel will
    // reclaim, and the garbage collector needs to know where the stack ends. The psABI wants it
    // 16-byte aligned.
    la sp, boot_stack_top
    li fp, 0
    la a0, kernel_image
    call Csos.Kernel.Program.Main

    // Main doesn't return; if it did, stop here.
1:  csrc sstatus, 2
    wfi
    j 1b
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

// What traps run on. They mustn't allocate, so they don't need much.
    .balign 4096
trap_stack_bottom:
    .skip 32 * 1024
trap_stack_top:
