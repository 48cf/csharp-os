// Interrupt entry: a stub for each of the 256 vectors, which all go to one common routine that
// saves the interrupted code's state, calls Csos.Kernel.Interrupts.Dispatch with it, and
// returns to it (with whatever Dispatch changed in it). And loading the GDT, which needs a far
// return to reload CS.

// The frame the common routine builds, from its lowest address (Csos.Kernel.Interrupts.InterruptFrame):
//   r15 r14 r13 r12 r11 r10 r9 r8 rbp rdi rsi rdx rcx rbx rax   pushed here
//   vector, error code                                           pushed by the stub (0 if the CPU pushes no error code)
//   rip cs rflags rsp ss                                         pushed by the CPU
#define FRAME_SIZE (15 * 8 + 2 * 8 + 5 * 8)

    .section .text

// The vectors for which the CPU pushes an error code: #DF 8, #TS 10, #NP 11, #SS 12, #GP 13,
// #PF 14, #AC 17, #CP 21, #VC 29, #SX 30.
.macro stub vector
    .balign 16
interrupt_stub_\vector:
    .if \vector == 8 || (\vector >= 10 && \vector <= 14) || \vector == 17 || \vector == 21 || \vector == 29 || \vector == 30
    .else
    push $0
    .endif
    push $\vector
    jmp interrupt_common
.endm

.altmacro
.set vector, 0
.rept 256
    stub %vector
    .set vector, vector + 1
.endr

// The common routine. Its unwind information describes the interrupted code's registers, as
// saved in the frame, so the unwinder can walk from Dispatch into the interrupted code (for a
// backtrace). It's a signal frame ('S'): the interrupted code's IP is an instruction, not a
// return address. The rules only hold from the call on, which is all the unwinder sees.
    .type interrupt_common, @function
interrupt_common:
    .cfi_startproc simple
    .cfi_signal_frame
    push %rax
    push %rbx
    push %rcx
    push %rdx
    push %rsi
    push %rdi
    push %rbp
    push %r8
    push %r9
    push %r10
    push %r11
    push %r12
    push %r13
    push %r14
    push %r15
    cld

    // rbx keeps the frame's address across the call (Dispatch preserves it); the CFA is the
    // frame's end, and each register is somewhere below it.
    mov %rsp, %rbx
    .cfi_def_cfa rbx, FRAME_SIZE
    .cfi_offset rsp, -16
    .cfi_offset rip, -40
    .cfi_offset rax, -64
    .cfi_offset rbx, -72
    .cfi_offset rcx, -80
    .cfi_offset rdx, -88
    .cfi_offset rsi, -96
    .cfi_offset rdi, -104
    .cfi_offset rbp, -112
    .cfi_offset r8, -120
    .cfi_offset r9, -128
    .cfi_offset r10, -136
    .cfi_offset r11, -144
    .cfi_offset r12, -152
    .cfi_offset r13, -160
    .cfi_offset r14, -168
    .cfi_offset r15, -176

    // Compiled C# uses the SSE registers, which the interrupted code may be using too: save
    // them (fxsave wants a 16-byte aligned area), and align the stack for the call.
    and $~0xf, %rsp
    sub $512, %rsp
    fxsave (%rsp)
    mov %rbx, %rdi
    call csos_interrupt_dispatch
    fxrstor (%rsp)
    mov %rbx, %rsp

    pop %r15
    pop %r14
    pop %r13
    pop %r12
    pop %r11
    pop %r10
    pop %r9
    pop %r8
    pop %rbp
    pop %rdi
    pop %rsi
    pop %rdx
    pop %rcx
    pop %rbx
    pop %rax
    add $16, %rsp   // the vector and error code
    iretq
    .cfi_endproc
    .size interrupt_common, . - interrupt_common

// void* csos_interrupt_stub(int vector): the address of the vector's stub, for the IDT.
    .global csos_interrupt_stub
    .type csos_interrupt_stub, @function
csos_interrupt_stub:
    .cfi_startproc
    movslq %edi, %rdi
    shl $4, %rdi
    lea interrupt_stub_0(%rip), %rax
    add %rdi, %rax
    ret
    .cfi_endproc
    .size csos_interrupt_stub, . - csos_interrupt_stub

// void csos_load_gdt(void* gdtr, ushort codeSelector, ushort dataSelector): loads the GDT, and
// reloads the segment registers from it (CS with a far return). Not GS: loading it would clear
// its base on some processors (AMD's), which points at the processor's processor statics.
    .global csos_load_gdt
    .type csos_load_gdt, @function
csos_load_gdt:
    .cfi_startproc
    lgdt (%rdi)
    mov %dx, %ds
    mov %dx, %es
    mov %dx, %ss
    xor %eax, %eax
    mov %ax, %fs
    movzwq %si, %rsi
    pop %rax            // the return address
    push %rsi
    push %rax
    lretq
    .cfi_endproc
    .size csos_load_gdt, . - csos_load_gdt
