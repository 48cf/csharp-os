// Switching between kernel threads (Csos.Kernel.Threading.Scheduler), and where a new thread
// starts.

#define SWITCH_FRAME 208

    .section .text

// void csos_switch_stack(void** saved, void* next): saves the registers calls preserve on this
// stack (ra, s0 to s11, and fs0 to fs11), stores the stack pointer in *saved, then switches to the
// stack next, which one of these (or Scheduler.NewStack) left, and returns to whatever saved it.
// Interrupts are disabled (the threads restore their own state).
    .global csos_switch_stack
    .type csos_switch_stack, @function
csos_switch_stack:
    .cfi_startproc
    addi sp, sp, -SWITCH_FRAME
    .cfi_adjust_cfa_offset SWITCH_FRAME
    sd ra, 0(sp)
    sd s0, 8(sp)
    sd s1, 16(sp)
    sd s2, 24(sp)
    sd s3, 32(sp)
    sd s4, 40(sp)
    sd s5, 48(sp)
    sd s6, 56(sp)
    sd s7, 64(sp)
    sd s8, 72(sp)
    sd s9, 80(sp)
    sd s10, 88(sp)
    sd s11, 96(sp)
    fsd fs0, 104(sp)
    fsd fs1, 112(sp)
    fsd fs2, 120(sp)
    fsd fs3, 128(sp)
    fsd fs4, 136(sp)
    fsd fs5, 144(sp)
    fsd fs6, 152(sp)
    fsd fs7, 160(sp)
    fsd fs8, 168(sp)
    fsd fs9, 176(sp)
    fsd fs10, 184(sp)
    fsd fs11, 192(sp)
    sd sp, 0(a0)
    mv sp, a1
    ld ra, 0(sp)
    ld s0, 8(sp)
    ld s1, 16(sp)
    ld s2, 24(sp)
    ld s3, 32(sp)
    ld s4, 40(sp)
    ld s5, 48(sp)
    ld s6, 56(sp)
    ld s7, 64(sp)
    ld s8, 72(sp)
    ld s9, 80(sp)
    ld s10, 88(sp)
    ld s11, 96(sp)
    fld fs0, 104(sp)
    fld fs1, 112(sp)
    fld fs2, 120(sp)
    fld fs3, 128(sp)
    fld fs4, 136(sp)
    fld fs5, 144(sp)
    fld fs6, 152(sp)
    fld fs7, 160(sp)
    fld fs8, 168(sp)
    fld fs9, 176(sp)
    fld fs10, 184(sp)
    fld fs11, 192(sp)
    addi sp, sp, SWITCH_FRAME
    .cfi_adjust_cfa_offset -SWITCH_FRAME
    ret
    .cfi_endproc
    .size csos_switch_stack, . - csos_switch_stack

// Where a new thread's stack returns to the first time it's switched to (its saved ra), on the
// stack's top. It calls Csos.Kernel.Threading.Scheduler.ThreadStart, which never returns.
    .global csos_thread_start
    .type csos_thread_start, @function
csos_thread_start:
    .cfi_startproc
    // The stack starts here: no return address, so unwinding stops at this frame.
    .cfi_undefined ra
    mv s0, zero
    call csos_thread_entry
    ebreak
    .cfi_endproc
    .size csos_thread_start, . - csos_thread_start

// void* csos_thread_start_address(void): csos_thread_start's address, for a new thread's stack.
    .global csos_thread_start_address
    .type csos_thread_start_address, @function
csos_thread_start_address:
    .cfi_startproc
    la a0, csos_thread_start
    ret
    .cfi_endproc
    .size csos_thread_start_address, . - csos_thread_start_address
