/* The kernel's layout: in the top 2 GiB of the address space, where Limine loads it and where
   the kernel code model (-mcmodel=kernel) puts code. Each kind of section gets its own
   page-aligned segment, so the bootloader maps them with the right permissions. */

OUTPUT_FORMAT(elf64-x86-64)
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

    .text : {
        *(.text .text.*)
    } :text

    . = ALIGN(CONSTANT(MAXPAGESIZE));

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

    .data : {
        *(.data .data.*)
    } :data

    .bss : {
        *(.bss .bss.*)
        *(COMMON)
    } :data

    /DISCARD/ : {
        *(.note .note.*)
        *(.comment)
    }
}
