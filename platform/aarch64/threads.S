// Switching between kernel threads (Csos.Kernel.Threading.Scheduler), and where a new thread
// starts.

#define SWITCH_FRAME 160

    .section .text

// void csos_switch_stack(void** saved, void* next): saves the registers calls preserve on this
// stack (x19 to x30, and d8 to d15), stores the stack pointer in *saved, then switches to the stack
// next, which one of these (or Scheduler.NewStack) left, and returns to whatever saved it.
// Interrupts are masked (the threads restore their own state). Threads run on SP_EL0, an
// interrupt's handler too (vectors.S), so that's the stack pointer this switches.
    .global csos_switch_stack
    .type csos_switch_stack, @function
csos_switch_stack:
    .cfi_startproc
    sub sp, sp, #SWITCH_FRAME
    .cfi_adjust_cfa_offset SWITCH_FRAME
    stp x19, x20, [sp, #0]
    stp x21, x22, [sp, #16]
    stp x23, x24, [sp, #32]
    stp x25, x26, [sp, #48]
    stp x27, x28, [sp, #64]
    stp x29, x30, [sp, #80]
    stp d8, d9, [sp, #96]
    stp d10, d11, [sp, #112]
    stp d12, d13, [sp, #128]
    stp d14, d15, [sp, #144]
    mov x2, sp
    str x2, [x0]
    mov sp, x1
    ldp x19, x20, [sp, #0]
    ldp x21, x22, [sp, #16]
    ldp x23, x24, [sp, #32]
    ldp x25, x26, [sp, #48]
    ldp x27, x28, [sp, #64]
    ldp x29, x30, [sp, #80]
    ldp d8, d9, [sp, #96]
    ldp d10, d11, [sp, #112]
    ldp d12, d13, [sp, #128]
    ldp d14, d15, [sp, #144]
    add sp, sp, #SWITCH_FRAME
    .cfi_adjust_cfa_offset -SWITCH_FRAME
    ret
    .cfi_endproc
    .size csos_switch_stack, . - csos_switch_stack

// Where a new thread's stack returns to the first time it's switched to (its saved x30), on the
// stack's top. It calls Csos.Kernel.Threading.Scheduler.ThreadStart, which never returns.
    .global csos_thread_start
    .type csos_thread_start, @function
csos_thread_start:
    .cfi_startproc
    // The stack starts here: no return address, so unwinding stops at this frame.
    .cfi_undefined x30
    mov x29, xzr
    bl csos_thread_entry
    brk #1
    .cfi_endproc
    .size csos_thread_start, . - csos_thread_start

// void* csos_thread_start_address(void): csos_thread_start's address, for a new thread's stack.
    .global csos_thread_start_address
    .type csos_thread_start_address, @function
csos_thread_start_address:
    .cfi_startproc
    adrp x0, csos_thread_start
    add x0, x0, :lo12:csos_thread_start
    ret
    .cfi_endproc
    .size csos_thread_start_address, . - csos_thread_start_address
