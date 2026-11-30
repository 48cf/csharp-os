// Exception entry: the vector table VBAR_EL1 points at, whose entries all go to one common
// routine that saves the interrupted code's state, calls csos_exception_dispatch
// (Csos.Kernel.Interrupts.ExceptionVectors.Dispatch) with it, and returns to it (with whatever
// Dispatch changed in it: ELR, to step over a brk, say).
//
// The kernel runs on SP_EL0 (Csos.Kernel.Program.Start), so taking an exception switches to
// SP_EL1. A synchronous exception or an SError stays there: on a stack of its own, which is good
// even when the kernel's stack isn't (it overflowed into its guard page). An IRQ or FIQ goes back to SP_EL0, and its
// frame goes on the interrupted thread's own stack, as on x86-64: its handler may switch threads
// at the end (preempting this one), and the frame stays on the thread's stack until it's resumed.
// The table's "current EL with SP0" entries are the usual ones; its "current EL with SPx" entries
// are for an exception taken while already on the exception stack (a fault in a handler).
// Exceptions from lower ELs or AArch32 don't happen: csos has no user mode.
//
// Under VHE (Limine enters at EL2 when it can), the _EL1 registers named here are the EL2 ones.

// The frame the routine builds, from its lowest address (Csos.Kernel.Interrupts.ExceptionFrame):
//   x0 to x30, sp           the interrupted code's general registers and stack pointer
//   elr, spsr               where it was and its PSTATE
//   esr, far                why the exception was taken, and the faulting address (for aborts)
//   kind, padding           what was taken (EXCEPTION_*), and on which stack (KIND_ON_SPX)
//   q0 to q31, fpcr, fpsr   its FP/SIMD state, which compiled C# uses too (not in the C# struct)
#define FRAME_GENERAL 304
#define FRAME_SIZE (FRAME_GENERAL + 32 * 16 + 16)

#define EXCEPTION_SYNC 0
#define EXCEPTION_IRQ 1
#define EXCEPTION_FIQ 2
#define EXCEPTION_SERROR 3
#define KIND_ON_SPX 4

// An entry: 32 instructions at most. It saves x0 and x1, which it needs for the kind and for
// the interrupted code's stack pointer: SP_EL0's, or, on the exception stack already, what it was
// before this frame.
.macro entry kind, spx
    .balign 0x80
    sub sp, sp, #FRAME_SIZE
    stp x0, x1, [sp, #0]
    .if \spx
    mov x0, #(\kind | KIND_ON_SPX)
    add x1, sp, #FRAME_SIZE
    .else
    mov x0, #\kind
    mrs x1, sp_el0
    .endif
    b exception_common
.endm

// An entry for an IRQ or FIQ from SP_EL0: back to SP_EL0, which is its frame's stack.
.macro interrupt_entry kind
    .balign 0x80
    msr spsel, #0
    sub sp, sp, #FRAME_SIZE
    stp x0, x1, [sp, #0]
    mov x0, #\kind
    add x1, sp, #FRAME_SIZE
    b exception_common
.endm

// An entry for exceptions that can't happen (from a lower EL): stop.
.macro unexpected
    .balign 0x80
1:  wfi
    b 1b
.endm

    .section .text
    .balign 0x800
    .global csos_exception_vectors
csos_exception_vectors:
    // Current EL, SP_EL0: the kernel's usual state.
    entry EXCEPTION_SYNC, 0
    interrupt_entry EXCEPTION_IRQ
    interrupt_entry EXCEPTION_FIQ
    entry EXCEPTION_SERROR, 0
    // Current EL, SPx: taken on the exception stack.
    entry EXCEPTION_SYNC, 1
    entry EXCEPTION_IRQ, 1
    entry EXCEPTION_FIQ, 1
    entry EXCEPTION_SERROR, 1
    // Lower EL, AArch64; lower EL, AArch32.
    .rept 8
    unexpected
    .endr

// The common routine. Its unwind information describes the interrupted code's registers, as
// saved in the frame, so the unwinder can walk from Dispatch into the interrupted code (for a
// backtrace). It's a signal frame ('S'): the interrupted code's PC is an instruction, not a
// return address; and that PC is ELR, so the return address's column is DWARF's PC (32), saved
// as elr, rather than x30. The rules only hold from the call on, which is all the unwinder sees.
    .type exception_common, @function
exception_common:
    .cfi_startproc simple
    .cfi_signal_frame
    .cfi_return_column 32
    stp x2, x3, [sp, #16]
    stp x4, x5, [sp, #32]
    stp x6, x7, [sp, #48]
    stp x8, x9, [sp, #64]
    stp x10, x11, [sp, #80]
    stp x12, x13, [sp, #96]
    stp x14, x15, [sp, #112]
    stp x16, x17, [sp, #128]
    stp x18, x19, [sp, #144]
    stp x20, x21, [sp, #160]
    stp x22, x23, [sp, #176]
    stp x24, x25, [sp, #192]
    stp x26, x27, [sp, #208]
    stp x28, x29, [sp, #224]
    stp x30, x1, [sp, #240]
    mrs x2, elr_el1
    mrs x3, spsr_el1
    stp x2, x3, [sp, #256]
    mrs x2, esr_el1
    mrs x3, far_el1
    stp x2, x3, [sp, #272]
    str x0, [sp, #288]

    // x19 keeps the frame's address across the call (Dispatch preserves it); the CFA is the
    // frame's end, and each register is somewhere below it.
    mov x19, sp
    .cfi_def_cfa x19, FRAME_SIZE
    .cfi_offset x0, 0 - FRAME_SIZE
    .cfi_offset x1, 8 - FRAME_SIZE
    .cfi_offset x2, 16 - FRAME_SIZE
    .cfi_offset x3, 24 - FRAME_SIZE
    .cfi_offset x4, 32 - FRAME_SIZE
    .cfi_offset x5, 40 - FRAME_SIZE
    .cfi_offset x6, 48 - FRAME_SIZE
    .cfi_offset x7, 56 - FRAME_SIZE
    .cfi_offset x8, 64 - FRAME_SIZE
    .cfi_offset x9, 72 - FRAME_SIZE
    .cfi_offset x10, 80 - FRAME_SIZE
    .cfi_offset x11, 88 - FRAME_SIZE
    .cfi_offset x12, 96 - FRAME_SIZE
    .cfi_offset x13, 104 - FRAME_SIZE
    .cfi_offset x14, 112 - FRAME_SIZE
    .cfi_offset x15, 120 - FRAME_SIZE
    .cfi_offset x16, 128 - FRAME_SIZE
    .cfi_offset x17, 136 - FRAME_SIZE
    .cfi_offset x18, 144 - FRAME_SIZE
    .cfi_offset x19, 152 - FRAME_SIZE
    .cfi_offset x20, 160 - FRAME_SIZE
    .cfi_offset x21, 168 - FRAME_SIZE
    .cfi_offset x22, 176 - FRAME_SIZE
    .cfi_offset x23, 184 - FRAME_SIZE
    .cfi_offset x24, 192 - FRAME_SIZE
    .cfi_offset x25, 200 - FRAME_SIZE
    .cfi_offset x26, 208 - FRAME_SIZE
    .cfi_offset x27, 216 - FRAME_SIZE
    .cfi_offset x28, 224 - FRAME_SIZE
    .cfi_offset x29, 232 - FRAME_SIZE
    .cfi_offset x30, 240 - FRAME_SIZE
    .cfi_offset sp, 248 - FRAME_SIZE
    .cfi_offset 32, 256 - FRAME_SIZE

    stp q0, q1, [sp, #(FRAME_GENERAL + 0)]
    stp q2, q3, [sp, #(FRAME_GENERAL + 32)]
    stp q4, q5, [sp, #(FRAME_GENERAL + 64)]
    stp q6, q7, [sp, #(FRAME_GENERAL + 96)]
    stp q8, q9, [sp, #(FRAME_GENERAL + 128)]
    stp q10, q11, [sp, #(FRAME_GENERAL + 160)]
    stp q12, q13, [sp, #(FRAME_GENERAL + 192)]
    stp q14, q15, [sp, #(FRAME_GENERAL + 224)]
    stp q16, q17, [sp, #(FRAME_GENERAL + 256)]
    stp q18, q19, [sp, #(FRAME_GENERAL + 288)]
    stp q20, q21, [sp, #(FRAME_GENERAL + 320)]
    stp q22, q23, [sp, #(FRAME_GENERAL + 352)]
    stp q24, q25, [sp, #(FRAME_GENERAL + 384)]
    stp q26, q27, [sp, #(FRAME_GENERAL + 416)]
    stp q28, q29, [sp, #(FRAME_GENERAL + 448)]
    stp q30, q31, [sp, #(FRAME_GENERAL + 480)]
    mrs x2, fpcr
    mrs x3, fpsr
    add x4, sp, #(FRAME_GENERAL + 512)     // past stp's reach from sp
    stp x2, x3, [x4]

    mov x0, sp
    bl csos_exception_dispatch

    add x4, sp, #(FRAME_GENERAL + 512)
    ldp x2, x3, [x4]
    msr fpcr, x2
    msr fpsr, x3
    ldp q0, q1, [sp, #(FRAME_GENERAL + 0)]
    ldp q2, q3, [sp, #(FRAME_GENERAL + 32)]
    ldp q4, q5, [sp, #(FRAME_GENERAL + 64)]
    ldp q6, q7, [sp, #(FRAME_GENERAL + 96)]
    ldp q8, q9, [sp, #(FRAME_GENERAL + 128)]
    ldp q10, q11, [sp, #(FRAME_GENERAL + 160)]
    ldp q12, q13, [sp, #(FRAME_GENERAL + 192)]
    ldp q14, q15, [sp, #(FRAME_GENERAL + 224)]
    ldp q16, q17, [sp, #(FRAME_GENERAL + 256)]
    ldp q18, q19, [sp, #(FRAME_GENERAL + 288)]
    ldp q20, q21, [sp, #(FRAME_GENERAL + 320)]
    ldp q22, q23, [sp, #(FRAME_GENERAL + 352)]
    ldp q24, q25, [sp, #(FRAME_GENERAL + 384)]
    ldp q26, q27, [sp, #(FRAME_GENERAL + 416)]
    ldp q28, q29, [sp, #(FRAME_GENERAL + 448)]
    ldp q30, q31, [sp, #(FRAME_GENERAL + 480)]

    // ELR and SPSR as Dispatch left them. (The stack pointer isn't restored: Dispatch can't
    // move the interrupted code's stack. Popping the frame off whichever stack it's on, SP_EL1's
    // or SP_EL0's, leaves that stack as it was; eret returns to SP_EL0, as SPSR says.)
    ldp x2, x3, [sp, #256]
    msr elr_el1, x2
    msr spsr_el1, x3
    ldp x2, x3, [sp, #16]
    ldp x4, x5, [sp, #32]
    ldp x6, x7, [sp, #48]
    ldp x8, x9, [sp, #64]
    ldp x10, x11, [sp, #80]
    ldp x12, x13, [sp, #96]
    ldp x14, x15, [sp, #112]
    ldp x16, x17, [sp, #128]
    // Not x18: it's the processor's (its processor statics), and the thread may be resumed on
    // another processor than the one it was interrupted on.
    ldr x19, [sp, #152]
    ldp x20, x21, [sp, #160]
    ldp x22, x23, [sp, #176]
    ldp x24, x25, [sp, #192]
    ldp x26, x27, [sp, #208]
    ldp x28, x29, [sp, #224]
    ldr x30, [sp, #240]
    ldp x0, x1, [sp, #0]
    add sp, sp, #FRAME_SIZE
    eret
    .cfi_endproc
    .size exception_common, . - exception_common

// void* csos_exception_vector_table(void): the table's address, for VBAR_EL1.
    .global csos_exception_vector_table
    .type csos_exception_vector_table, @function
csos_exception_vector_table:
    .cfi_startproc
    adrp x0, csos_exception_vectors
    add x0, x0, :lo12:csos_exception_vectors
    ret
    .cfi_endproc
    .size csos_exception_vector_table, . - csos_exception_vector_table
