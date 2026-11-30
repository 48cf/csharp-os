// Trap entry: stvec points here (direct mode: every trap, exception or interrupt, comes to one
// place). It saves the interrupted code's state, calls csos_trap_dispatch
// (Csos.Kernel.Interrupts.TrapVectors.Dispatch) with it, and returns to it (with whatever
// Dispatch changed in it: sepc, to step over an ebreak, say).
//
// Exceptions run on a stack of their own: sscratch holds its top, and entry swaps it with sp.
// While an exception is being handled, sscratch is 0, so a trap in a handler (a fault: interrupts
// stay off) stays on the trap stack, below the first one's frame. Interrupts go back to the
// interrupted thread's own stack, as on x86-64, leaving sscratch the trap stack's top: an
// interrupt's handler may switch threads at the end (preempting this one), and the frame stays on
// the thread's stack until it's resumed. The kernel has no user mode, so every trap is from S-mode.

// The frame, from its lowest address (Csos.Kernel.Interrupts.TrapFrame):
//   x0 to x31        the interrupted code's registers (x0's slot is unused; x2's is its sp)
//   sepc, sstatus    where it was, and its status
//   scause, stval    why the trap was taken (bit 63: an interrupt), and the faulting address or instruction
//   stack, padding   where the frame is: STACK_* (what was taken on the trap stack, and how)
//   f0 to f31, fcsr  its FP state, which compiled C# uses too (not in the C# struct)
#define FRAME_GENERAL 304
#define FRAME_SIZE (FRAME_GENERAL + 32 * 8 + 16)

// An exception, taken from the thread's stack onto the trap stack.
#define STACK_EXCEPTION 0
// A trap taken while handling an exception, on the trap stack already.
#define STACK_NESTED 1
// An interrupt, whose frame is on the interrupted thread's stack.
#define STACK_INTERRUPT 2

    .section .text
    .balign 4
    .global csos_trap_entry
    .type csos_trap_entry, @function
csos_trap_entry:
    .cfi_startproc simple
    .cfi_signal_frame
    .cfi_return_column 64
    csrrw sp, sscratch, sp
    bnez sp, 1f
    // sscratch was 0: a trap while handling one, on the trap stack already. Back to that stack.
    csrrw sp, sscratch, sp
    addi sp, sp, -FRAME_SIZE
    sd t0, 40(sp)
    addi t0, sp, FRAME_SIZE
    sd t0, 16(sp)
    li t0, STACK_NESTED
    j 2f
1:  // From a thread's stack: sscratch has its sp, and sp is the trap stack's top. The word below
    // the top keeps t0 while scause says which this is.
    sd t0, -8(sp)
    csrr t0, scause
    bltz t0, 4f
    // An exception. Traps from now on stay on the trap stack.
    ld t0, -8(sp)
    addi sp, sp, -FRAME_SIZE
    sd t0, 40(sp)
    csrr t0, sscratch
    sd t0, 16(sp)
    csrw sscratch, zero
    li t0, STACK_EXCEPTION
    j 2f
4:  // An interrupt (scause's bit 63): back to the thread's stack, for the frame.
    csrrw sp, sscratch, sp
    addi sp, sp, -FRAME_SIZE
    sd t1, 48(sp)
    csrr t1, sscratch
    ld t0, -8(t1)
    sd t0, 40(sp)
    ld t1, 48(sp)
    addi t0, sp, FRAME_SIZE
    sd t0, 16(sp)
    li t0, STACK_INTERRUPT
2:  sd t0, 288(sp)
    sd ra, 8(sp)
    sd gp, 24(sp)
    sd tp, 32(sp)
    sd t1, 48(sp)
    sd t2, 56(sp)
    sd s0, 64(sp)
    sd s1, 72(sp)
    sd a0, 80(sp)
    sd a1, 88(sp)
    sd a2, 96(sp)
    sd a3, 104(sp)
    sd a4, 112(sp)
    sd a5, 120(sp)
    sd a6, 128(sp)
    sd a7, 136(sp)
    sd s2, 144(sp)
    sd s3, 152(sp)
    sd s4, 160(sp)
    sd s5, 168(sp)
    sd s6, 176(sp)
    sd s7, 184(sp)
    sd s8, 192(sp)
    sd s9, 200(sp)
    sd s10, 208(sp)
    sd s11, 216(sp)
    sd t3, 224(sp)
    sd t4, 232(sp)
    sd t5, 240(sp)
    sd t6, 248(sp)
    csrr t0, sepc
    sd t0, 256(sp)
    csrr t0, sstatus
    sd t0, 264(sp)
    csrr t0, scause
    sd t0, 272(sp)
    csrr t0, stval
    sd t0, 280(sp)

    // s1 keeps the frame's address across the call (Dispatch preserves it); the CFA is the
    // frame's end, and each register is somewhere below it. The interrupted code's PC is sepc,
    // in column 64 (the return address's).
    mv s1, sp
    .cfi_def_cfa s1, FRAME_SIZE
    .cfi_offset ra, 8 - FRAME_SIZE
    .cfi_offset sp, 16 - FRAME_SIZE
    .cfi_offset gp, 24 - FRAME_SIZE
    .cfi_offset tp, 32 - FRAME_SIZE
    .cfi_offset t0, 40 - FRAME_SIZE
    .cfi_offset t1, 48 - FRAME_SIZE
    .cfi_offset t2, 56 - FRAME_SIZE
    .cfi_offset s0, 64 - FRAME_SIZE
    .cfi_offset s1, 72 - FRAME_SIZE
    .cfi_offset a0, 80 - FRAME_SIZE
    .cfi_offset a1, 88 - FRAME_SIZE
    .cfi_offset a2, 96 - FRAME_SIZE
    .cfi_offset a3, 104 - FRAME_SIZE
    .cfi_offset a4, 112 - FRAME_SIZE
    .cfi_offset a5, 120 - FRAME_SIZE
    .cfi_offset a6, 128 - FRAME_SIZE
    .cfi_offset a7, 136 - FRAME_SIZE
    .cfi_offset s2, 144 - FRAME_SIZE
    .cfi_offset s3, 152 - FRAME_SIZE
    .cfi_offset s4, 160 - FRAME_SIZE
    .cfi_offset s5, 168 - FRAME_SIZE
    .cfi_offset s6, 176 - FRAME_SIZE
    .cfi_offset s7, 184 - FRAME_SIZE
    .cfi_offset s8, 192 - FRAME_SIZE
    .cfi_offset s9, 200 - FRAME_SIZE
    .cfi_offset s10, 208 - FRAME_SIZE
    .cfi_offset s11, 216 - FRAME_SIZE
    .cfi_offset t3, 224 - FRAME_SIZE
    .cfi_offset t4, 232 - FRAME_SIZE
    .cfi_offset t5, 240 - FRAME_SIZE
    .cfi_offset t6, 248 - FRAME_SIZE
    .cfi_offset 64, 256 - FRAME_SIZE

    fsd f0, (FRAME_GENERAL + 0)(sp)
    fsd f1, (FRAME_GENERAL + 8)(sp)
    fsd f2, (FRAME_GENERAL + 16)(sp)
    fsd f3, (FRAME_GENERAL + 24)(sp)
    fsd f4, (FRAME_GENERAL + 32)(sp)
    fsd f5, (FRAME_GENERAL + 40)(sp)
    fsd f6, (FRAME_GENERAL + 48)(sp)
    fsd f7, (FRAME_GENERAL + 56)(sp)
    fsd f8, (FRAME_GENERAL + 64)(sp)
    fsd f9, (FRAME_GENERAL + 72)(sp)
    fsd f10, (FRAME_GENERAL + 80)(sp)
    fsd f11, (FRAME_GENERAL + 88)(sp)
    fsd f12, (FRAME_GENERAL + 96)(sp)
    fsd f13, (FRAME_GENERAL + 104)(sp)
    fsd f14, (FRAME_GENERAL + 112)(sp)
    fsd f15, (FRAME_GENERAL + 120)(sp)
    fsd f16, (FRAME_GENERAL + 128)(sp)
    fsd f17, (FRAME_GENERAL + 136)(sp)
    fsd f18, (FRAME_GENERAL + 144)(sp)
    fsd f19, (FRAME_GENERAL + 152)(sp)
    fsd f20, (FRAME_GENERAL + 160)(sp)
    fsd f21, (FRAME_GENERAL + 168)(sp)
    fsd f22, (FRAME_GENERAL + 176)(sp)
    fsd f23, (FRAME_GENERAL + 184)(sp)
    fsd f24, (FRAME_GENERAL + 192)(sp)
    fsd f25, (FRAME_GENERAL + 200)(sp)
    fsd f26, (FRAME_GENERAL + 208)(sp)
    fsd f27, (FRAME_GENERAL + 216)(sp)
    fsd f28, (FRAME_GENERAL + 224)(sp)
    fsd f29, (FRAME_GENERAL + 232)(sp)
    fsd f30, (FRAME_GENERAL + 240)(sp)
    fsd f31, (FRAME_GENERAL + 248)(sp)
    frcsr t0
    sd t0, (FRAME_GENERAL + 256)(sp)

    mv a0, sp
    call csos_trap_dispatch

    ld t0, (FRAME_GENERAL + 256)(sp)
    fscsr t0
    fld f0, (FRAME_GENERAL + 0)(sp)
    fld f1, (FRAME_GENERAL + 8)(sp)
    fld f2, (FRAME_GENERAL + 16)(sp)
    fld f3, (FRAME_GENERAL + 24)(sp)
    fld f4, (FRAME_GENERAL + 32)(sp)
    fld f5, (FRAME_GENERAL + 40)(sp)
    fld f6, (FRAME_GENERAL + 48)(sp)
    fld f7, (FRAME_GENERAL + 56)(sp)
    fld f8, (FRAME_GENERAL + 64)(sp)
    fld f9, (FRAME_GENERAL + 72)(sp)
    fld f10, (FRAME_GENERAL + 80)(sp)
    fld f11, (FRAME_GENERAL + 88)(sp)
    fld f12, (FRAME_GENERAL + 96)(sp)
    fld f13, (FRAME_GENERAL + 104)(sp)
    fld f14, (FRAME_GENERAL + 112)(sp)
    fld f15, (FRAME_GENERAL + 120)(sp)
    fld f16, (FRAME_GENERAL + 128)(sp)
    fld f17, (FRAME_GENERAL + 136)(sp)
    fld f18, (FRAME_GENERAL + 144)(sp)
    fld f19, (FRAME_GENERAL + 152)(sp)
    fld f20, (FRAME_GENERAL + 160)(sp)
    fld f21, (FRAME_GENERAL + 168)(sp)
    fld f22, (FRAME_GENERAL + 176)(sp)
    fld f23, (FRAME_GENERAL + 184)(sp)
    fld f24, (FRAME_GENERAL + 192)(sp)
    fld f25, (FRAME_GENERAL + 200)(sp)
    fld f26, (FRAME_GENERAL + 208)(sp)
    fld f27, (FRAME_GENERAL + 216)(sp)
    fld f28, (FRAME_GENERAL + 224)(sp)
    fld f29, (FRAME_GENERAL + 232)(sp)
    fld f30, (FRAME_GENERAL + 240)(sp)
    fld f31, (FRAME_GENERAL + 248)(sp)

    // sepc and sstatus as Dispatch left them (sstatus's SPIE and SPP say what sret returns to).
    // Leaving an exception taken from a thread's stack, sscratch is the trap stack's top again
    // (an interrupt left it so). (The stack pointer isn't restored from the frame but last:
    // Dispatch can't move the interrupted code's stack.)
    ld t0, 256(sp)
    csrw sepc, t0
    ld t0, 264(sp)
    csrw sstatus, t0
    ld t0, 288(sp)
    bnez t0, 3f
    addi t0, sp, FRAME_SIZE
    csrw sscratch, t0
3:  ld ra, 8(sp)
    ld gp, 24(sp)
    // Not tp: it's the processor's (its processor statics), and the thread may be resumed on
    // another processor than the one it was interrupted on.
    ld t0, 40(sp)
    ld t1, 48(sp)
    ld t2, 56(sp)
    ld s0, 64(sp)
    ld s1, 72(sp)
    ld a0, 80(sp)
    ld a1, 88(sp)
    ld a2, 96(sp)
    ld a3, 104(sp)
    ld a4, 112(sp)
    ld a5, 120(sp)
    ld a6, 128(sp)
    ld a7, 136(sp)
    ld s2, 144(sp)
    ld s3, 152(sp)
    ld s4, 160(sp)
    ld s5, 168(sp)
    ld s6, 176(sp)
    ld s7, 184(sp)
    ld s8, 192(sp)
    ld s9, 200(sp)
    ld s10, 208(sp)
    ld s11, 216(sp)
    ld t3, 224(sp)
    ld t4, 232(sp)
    ld t5, 240(sp)
    ld t6, 248(sp)
    ld sp, 16(sp)
    sret
    .cfi_endproc
    .size csos_trap_entry, . - csos_trap_entry

// void* csos_trap_vector(void): csos_trap_entry's address, for stvec.
    .global csos_trap_vector
    .type csos_trap_vector, @function
csos_trap_vector:
    .cfi_startproc
    la a0, csos_trap_entry
    ret
    .cfi_endproc
    .size csos_trap_vector, . - csos_trap_vector
