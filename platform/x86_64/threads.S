// Switching between kernel threads (Csos.Kernel.Threading.Scheduler), and where a new thread
// starts.

    .section .text

// void csos_switch_stack(void** saved, void* next): saves the registers calls preserve on this
// stack, stores the stack pointer in *saved, then switches to the stack next, which one of these
// (or Scheduler.NewStack) left, and returns to whatever saved it. Interrupts are disabled (the
// threads restore their own state). SSE has no registers calls preserve; MXCSR's and the x87
// control word's are the kernel's defaults, which nothing changes.
    .global csos_switch_stack
    .type csos_switch_stack, @function
csos_switch_stack:
    .cfi_startproc
    push %rbp
    .cfi_adjust_cfa_offset 8
    push %rbx
    .cfi_adjust_cfa_offset 8
    push %r12
    .cfi_adjust_cfa_offset 8
    push %r13
    .cfi_adjust_cfa_offset 8
    push %r14
    .cfi_adjust_cfa_offset 8
    push %r15
    .cfi_adjust_cfa_offset 8
    mov %rsp, (%rdi)
    mov %rsi, %rsp
    pop %r15
    .cfi_adjust_cfa_offset -8
    pop %r14
    .cfi_adjust_cfa_offset -8
    pop %r13
    .cfi_adjust_cfa_offset -8
    pop %r12
    .cfi_adjust_cfa_offset -8
    pop %rbx
    .cfi_adjust_cfa_offset -8
    pop %rbp
    .cfi_adjust_cfa_offset -8
    ret
    .cfi_endproc
    .size csos_switch_stack, . - csos_switch_stack

// Where a new thread's stack returns to the first time it's switched to: on the stack's top, which
// is 16-byte aligned, as the call wants. It calls Csos.Kernel.Threading.Scheduler.ThreadStart,
// which never returns.
    .global csos_thread_start
    .type csos_thread_start, @function
csos_thread_start:
    .cfi_startproc
    // The stack starts here: no return address, so unwinding stops at this frame.
    .cfi_undefined rip
    xor %ebp, %ebp
    call csos_thread_entry
    ud2
    .cfi_endproc
    .size csos_thread_start, . - csos_thread_start

// void* csos_thread_start_address(void): csos_thread_start's address, for a new thread's stack.
    .global csos_thread_start_address
    .type csos_thread_start_address, @function
csos_thread_start_address:
    .cfi_startproc
    lea csos_thread_start(%rip), %rax
    ret
    .cfi_endproc
    .size csos_thread_start_address, . - csos_thread_start_address
