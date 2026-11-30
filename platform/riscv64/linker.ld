/* The kernel's layout: in the top 2 GiB of the address space, where Limine loads it (the medany
   code model reaches it with auipc, which is PC-relative). Each kind of section gets its own
   page-aligned segment, so the bootloader maps them with the right permissions, and so does
   the kernel when it makes its own page tables: the __*_start and __*_end symbols tell it where
   they are (Csos.Kernel.Program.Start passes them to Main). */

OUTPUT_FORMAT(elf64-littleriscv)
ENTRY(_start)

PHDRS
{
    text    PT_LOAD FLAGS((1 << 0) | (1 << 2));    /* read, execute */
    rodata  PT_LOAD FLAGS((1 << 2));               /* read */
    data    PT_LOAD FLAGS((1 << 1) | (1 << 2));    /* read, write */
}

SECTIONS
{
    . = 0xffffffff80000000;
    __kernel_start = .;

    .text : {
        *(.text .text.*)
    } :text

    . = ALIGN(CONSTANT(MAXPAGESIZE));
    __text_end = .;
    __rodata_start = .;

    .rodata : {
        *(.rodata .rodata.*)
        *(.gcc_except_table .gcc_except_table.*)
    } :rodata

    /* The unwind tables exceptions unwind with, and the linker's sorted index of them
       (ld.lld --eh-frame-hdr), where Csos.Unwinder looks functions up. */
    .eh_frame_hdr : {
        __eh_frame_hdr_start = .;
        *(.eh_frame_hdr)
    } :rodata

    .eh_frame : {
        KEEP(*(.eh_frame))
    } :rodata

    . = ALIGN(CONSTANT(MAXPAGESIZE));
    __rodata_end = .;
    __data_start = .;

    .data : {
        *(.data .data.*)
    } :data

    /* Addresses of symbols code reaches indirectly (AArch64's small code model reaches external
       ones, such as __eh_frame_hdr_start, through it): inside __kernel_end, so it's mapped. */
    .got : {
        *(.got .got.*)
    } :data

    .bss : {
        *(.bss .bss.*)
        *(COMMON)

        /* The stack Main runs on: the kernel leaves its lowest page unmapped, as a guard, so
           overflowing it faults there rather than overwriting what's below it. */
        . = ALIGN(4096);
        __boot_stack_bottom = .;
        . += 256K;
        __boot_stack_top = .;

        /* What traps run on (sscratch holds its top). They mustn't allocate, so they don't need
           much. */
        . = ALIGN(4096);
        . += 32K;
        __trap_stack_top = .;
    } :data

    . = ALIGN(CONSTANT(MAXPAGESIZE));
    __kernel_end = .;

    /DISCARD/ : {
        *(.note .note.*)
        *(.comment)
    }
}
