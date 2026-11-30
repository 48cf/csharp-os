# make            build everything (csosc and the IL of everything under src/)
# make kernel     ... and compile and link the kernel: build/kernel.ll, build/kernel.elf
# make iso        ... and make a bootable image with Limine: build/csos.iso
# make run        ... and boot it in QEMU, with the serial port on stdio
# make boot-test  ... and boot it without a display, checking that it gets to "csos: boot ok" (with APICs, without, and on microvm)
# make fault-test ... and boot it to fault on purpose, checking that it stops with a backtrace
# make dump       ... print what csosc reads from the kernel, runtime and core library
# make roots      ... list the [UnmanagedCallersOnly] methods csosc starts compiling from
# make reachable  ... list every method csosc would compile, and what reached it
# make acpi-dump  ... and boot it to dump QEMU's ACPI tables into src/Csos.Acpi.Tests/Tables/
# make fdt-dump   dump the device tree of QEMU's arm virt machine into src/Csos.Fdt.Tests/Trees/
# make test       run csosc's tests (needs LLVM's opt and lli on PATH), Csos.Acpi's (needs iasl) and Csos.Fdt's (needs dtc)
# make clean      remove build/
#
# The first make iso downloads Limine's binary release into build/limine.

DOTNET ?= dotnet
QEMU ?= qemu-system-x86_64
# A PCI Express root port with a device behind it, so there's a bridge to enumerate through
# (virtio-rng, modern only there, without MSI-X: its interrupt is INTx, routed through the
# bridge), and a virtio disk on the root bus (transitional, with MSI-X), whose image is
# build/disk.img (a snapshot: writes don't change it).
QEMUFLAGS ?= -M q35 -m 256M -device pcie-root-port,id=rp0,chassis=1 -device virtio-rng-pci,bus=rp0,vectors=0 \
	-drive file=build/disk.img,if=none,id=disk0,format=raw,snapshot=on -device virtio-blk-pci,drive=disk0
export QEMUFLAGS
KVM := $(shell [ -w /dev/kvm ] && echo -enable-kvm -cpu host)

BIN := build/bin
CSOSC := $(DOTNET) $(BIN)/csosc/debug/csosc.dll
TARGET := x86_64-unknown-none-elf
ASSEMBLIES := \
	$(BIN)/Csos.Kernel/debug/Csos.Kernel.dll \
	$(BIN)/Csos.Runtime/debug/Csos.Runtime.dll \
	$(BIN)/Csos.Unwinder/debug/Csos.Unwinder.dll \
	$(BIN)/Csos.Acpi/debug/Csos.Acpi.dll \
	$(BIN)/Csos.CoreLib/debug/Csos.CoreLib.dll

LIMINE := build/limine
LIMINE_BRANCH := v11.x-binary
ISO := build/csos.iso

.PHONY: all kernel iso run boot-test fault-test acpi-dump fdt-dump dump roots reachable test clean

# dotnet build tracks its own dependencies, so these targets always run it.
all:
	$(DOTNET) build csos.slnx -nologo -v q

# -mcmodel=kernel: the kernel lives in the top 2 GiB of the address space (platform/x86_64/linker.ld).
kernel: all
	$(CSOSC) compile --target $(TARGET) -o build/kernel.ll $(ASSEMBLIES)
	clang --target=$(TARGET) -O2 -mcmodel=kernel -c build/kernel.ll -o build/kernel.o
	clang --target=$(TARGET) -c platform/x86_64/entry.S -o build/entry.o
	clang --target=$(TARGET) -c platform/x86_64/interrupts.S -o build/interrupts.o
	ld.lld -m elf_x86_64 -nostdlib -static -z max-page-size=0x1000 --eh-frame-hdr -T platform/x86_64/linker.ld \
		build/entry.o build/interrupts.o build/kernel.o -o build/kernel.elf

$(LIMINE)/limine:
	rm -rf $(LIMINE)
	git clone --depth=1 --branch=$(LIMINE_BRANCH) https://github.com/limine-bootloader/limine $(LIMINE)
	$(MAKE) -C $(LIMINE) CC=clang

# $(call make-iso,image,kernel command line): a bootable image of build/kernel.elf.
define make-iso
	rm -rf $(1).d
	mkdir -p $(1).d/boot/limine $(1).d/EFI/BOOT
	cp build/kernel.elf $(1).d/boot/
	sed 's|^\(    path: .*\)$$|\1\n    cmdline: $(2)|' platform/x86_64/limine.conf > $(1).d/boot/limine/limine.conf
	cp $(LIMINE)/limine-bios.sys $(LIMINE)/limine-bios-cd.bin $(LIMINE)/limine-uefi-cd.bin $(1).d/boot/limine/
	cp $(LIMINE)/BOOTX64.EFI $(1).d/EFI/BOOT/
	xorriso -as mkisofs -quiet -R -r -J -b boot/limine/limine-bios-cd.bin -no-emul-boot -boot-load-size 4 -boot-info-table \
		-hfsplus -apm-block-size 2048 --efi-boot boot/limine/limine-uefi-cd.bin -efi-boot-part --efi-boot-image \
		--protective-msdos-label $(1).d -o $(1)
	$(LIMINE)/limine bios-install $(1)
endef

iso: kernel $(LIMINE)/limine build/disk.img
	$(call make-iso,$(ISO),)

# The test disk: 1 MiB, starting with a line that says what it is.
build/disk.img:
	mkdir -p build
	printf 'csos test disk\n' > $@
	truncate -s 1M $@

run: iso
	$(QEMU) $(QEMUFLAGS) $(KVM) -cdrom $(ISO) -serial stdio

# QEMU's microvm: no PCI, virtio devices on memory-mapped registers (version 2, not legacy),
# booted by its SeaBIOS from the image as a read-only virtio disk; with the test disk too.
MICROVM_BIOS ?= $(firstword $(wildcard /usr/share/qemu/bios-microvm.bin /usr/share/seabios/bios-microvm.bin))
MICROVMFLAGS := -M microvm,acpi=on,pit=on,pic=on,rtc=on -m 256M -bios $(MICROVM_BIOS) -global virtio-mmio.force-legacy=false \
	-drive file=$(ISO),if=none,id=boot,format=raw,readonly=on -device virtio-blk-device,drive=boot,bootindex=0 \
	-drive file=build/disk.img,if=none,id=disk0,format=raw,snapshot=on -device virtio-blk-device,drive=disk0 \
	-device virtio-rng-device

# Boots it three times: as it is; with noapic on the command line (the 8259 PICs, the PIT as
# the clock, and virtio polled); and on microvm (virtio over MMIO).
boot-test: iso
	tools/boot-test.sh $(ISO) "csos: boot ok"
	$(call make-iso,build/csos-noapic.iso,noapic)
	tools/boot-test.sh build/csos-noapic.iso "csos: boot ok"
	QEMUFLAGS="$(MICROVMFLAGS)" tools/boot-test.sh $(ISO) "csos: boot ok"

# Boots with test=page-fault, then test=stack-overflow, on the command line: the kernel faults
# on purpose, and must stop with a backtrace.
fault-test: kernel $(LIMINE)/limine
	$(call make-iso,build/csos-page-fault.iso,test=page-fault)
	tools/boot-test.sh build/csos-page-fault.iso "csos: backtrace:"
	$(call make-iso,build/csos-stack-overflow.iso,test=stack-overflow)
	tools/boot-test.sh build/csos-stack-overflow.iso "csos: backtrace:"

# Boots with acpi-dump on the command line, and saves the ACPI tables QEMU gives the machine
# in src/Csos.Acpi.Tests/Tables/, for Csos.Acpi's tests: q35 (with QEMUFLAGS), and the older pc.
acpi-dump: kernel $(LIMINE)/limine
	$(call make-iso,build/csos-acpi-dump.iso,acpi-dump)
	rm -rf src/Csos.Acpi.Tests/Tables/qemu-q35 src/Csos.Acpi.Tests/Tables/qemu-pc
	tools/dump-acpi.sh build/csos-acpi-dump.iso src/Csos.Acpi.Tests/Tables/qemu-q35
	QEMUFLAGS="-M pc -m 256M" tools/dump-acpi.sh build/csos-acpi-dump.iso src/Csos.Acpi.Tests/Tables/qemu-pc

# The device tree QEMU gives its arm virt machine (with a PCI Express root port, as make run has
# on x86), for Csos.Fdt's tests; recompiled by dtc, which drops the padding QEMU leaves at the end.
fdt-dump:
	mkdir -p build src/Csos.Fdt.Tests/Trees
	qemu-system-aarch64 -M virt,gic-version=3,acpi=off,dumpdtb=build/qemu-virt.dtb -cpu cortex-a72 -m 256M \
		-device pcie-root-port,id=rp0,chassis=1 -device virtio-rng-pci,bus=rp0 -display none
	dtc -q -I dtb -O dtb -o src/Csos.Fdt.Tests/Trees/qemu-virt.dtb build/qemu-virt.dtb

dump: all
	$(CSOSC) dump $(ASSEMBLIES)

roots: all
	$(CSOSC) roots $(ASSEMBLIES)

reachable: all
	$(CSOSC) reachable $(ASSEMBLIES)

test:
	$(DOTNET) test csosc.Tests -nologo
	$(DOTNET) test src/Csos.Acpi.Tests -nologo
	$(DOTNET) test src/Csos.Fdt.Tests -nologo

clean:
	rm -rf build
