# make            build everything (csosc and the IL of everything under src/)
# make kernel     ... and compile and link the kernel: build/kernel.ll, build/kernel.elf
# make iso        ... and make a bootable image with Limine: build/csos.iso
# make run        ... and boot it in QEMU, with the serial port on stdio
# make boot-test  ... and boot it without a display, checking that it gets to "csos: boot ok"
# make dump       ... print what csosc reads from the kernel, runtime and core library
# make roots      ... list the [UnmanagedCallersOnly] methods csosc starts compiling from
# make reachable  ... list every method csosc would compile, and what reached it
# make test       run csosc's tests (needs LLVM's opt and lli on PATH)
# make clean      remove build/
#
# The first make iso downloads Limine's binary release into build/limine.

DOTNET ?= dotnet
QEMU ?= qemu-system-x86_64
QEMUFLAGS ?= -M q35 -m 256M
KVM := $(shell [ -w /dev/kvm ] && echo -enable-kvm -cpu host)

BIN := build/bin
CSOSC := $(DOTNET) $(BIN)/csosc/debug/csosc.dll
TARGET := x86_64-unknown-none-elf
ASSEMBLIES := \
	$(BIN)/Csos.Kernel/debug/Csos.Kernel.dll \
	$(BIN)/Csos.Runtime/debug/Csos.Runtime.dll \
	$(BIN)/Csos.Unwinder/debug/Csos.Unwinder.dll \
	$(BIN)/Csos.CoreLib/debug/Csos.CoreLib.dll

LIMINE := build/limine
LIMINE_BRANCH := v11.x-binary
ISO := build/csos.iso

.PHONY: all kernel iso run boot-test dump roots reachable test clean

# dotnet build tracks its own dependencies, so these targets always run it.
all:
	$(DOTNET) build csos.slnx -nologo -v q

# -mcmodel=kernel: the kernel lives in the top 2 GiB of the address space (platform/x86_64/linker.ld).
kernel: all
	$(CSOSC) compile --target $(TARGET) -o build/kernel.ll $(ASSEMBLIES)
	clang --target=$(TARGET) -O2 -mcmodel=kernel -c build/kernel.ll -o build/kernel.o
	clang --target=$(TARGET) -c platform/x86_64/entry.S -o build/entry.o
	ld.lld -m elf_x86_64 -nostdlib -static -z max-page-size=0x1000 --eh-frame-hdr -T platform/x86_64/linker.ld \
		build/entry.o build/kernel.o -o build/kernel.elf

$(LIMINE)/limine:
	rm -rf $(LIMINE)
	git clone --depth=1 --branch=$(LIMINE_BRANCH) https://github.com/limine-bootloader/limine $(LIMINE)
	$(MAKE) -C $(LIMINE) CC=clang

iso: kernel $(LIMINE)/limine
	rm -rf build/iso
	mkdir -p build/iso/boot/limine build/iso/EFI/BOOT
	cp build/kernel.elf build/iso/boot/
	cp platform/x86_64/limine.conf $(LIMINE)/limine-bios.sys $(LIMINE)/limine-bios-cd.bin $(LIMINE)/limine-uefi-cd.bin build/iso/boot/limine/
	cp $(LIMINE)/BOOTX64.EFI build/iso/EFI/BOOT/
	xorriso -as mkisofs -quiet -R -r -J -b boot/limine/limine-bios-cd.bin -no-emul-boot -boot-load-size 4 -boot-info-table \
		-hfsplus -apm-block-size 2048 --efi-boot boot/limine/limine-uefi-cd.bin -efi-boot-part --efi-boot-image \
		--protective-msdos-label build/iso -o $(ISO)
	$(LIMINE)/limine bios-install $(ISO)

run: iso
	$(QEMU) $(QEMUFLAGS) $(KVM) -cdrom $(ISO) -serial stdio

boot-test: iso
	tools/boot-test.sh $(ISO) "csos: boot ok"

dump: all
	$(CSOSC) dump $(ASSEMBLIES)

roots: all
	$(CSOSC) roots $(ASSEMBLIES)

reachable: all
	$(CSOSC) reachable $(ASSEMBLIES)

test:
	$(DOTNET) test csosc.Tests -nologo

clean:
	rm -rf build
