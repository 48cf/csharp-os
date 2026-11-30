# csos

An operating system written in C#. Roslyn compiles it to IL against its own core library, and
csosc, its compiler, compiles the IL ahead of time to native code through LLVM IR. It boots on
x86-64, AArch64 and RISC-V, in QEMU.

## Building and running

Needs the .NET 10 SDK, LLVM (clang, ld.lld and llvm-split), xorriso and QEMU. The first build of an image
downloads the Limine bootloader into `build/limine`, and the first boot on AArch64 or RISC-V
downloads EDK2's UEFI firmware into `build/edk2-ovmf`.

    make            # build csosc and the IL
    make kernel     # compile and link the kernel: build/$ARCH/kernel.elf
    make run        # boot it in QEMU, with the serial port on stdio
    make boot-test  # boot it without a display, and check it gets as far as "csos: boot ok"
    make test       # run the tests (they need LLVM's opt and lli, ACPICA's iasl, dtc, and
                    # QEMU's user mode for aarch64 and riscv64)

`ARCH` picks the architecture: `x86_64` (the default), `aarch64` or `riscv64`, as in
`make ARCH=aarch64 run`. The Makefile's header lists the rest of its targets.
