# make            build everything (csosc and the IL of everything under src/)
# make kernel     ... and compile and link the kernel: build/$(ARCH)/kernel.ll, build/$(ARCH)/kernel.elf
# make iso        ... and make a bootable image with Limine: build/$(ARCH)/csos.iso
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
# The first make iso downloads Limine's binary release into build/limine; and, for arm and RISC-V,
# the first boot downloads EDK2's UEFI firmware (osdev0's stable builds) into build/edk2-ovmf.
#
# ARCH=x86_64 (the default), ARCH=aarch64 or ARCH=riscv64 says which architecture the kernel, the
# image and QEMU are for: make ARCH=aarch64 run.

ARCH ?= x86_64
DOTNET ?= dotnet

# Both machines get a PCI Express root port with a device behind it, so there's a bridge to
# enumerate through (virtio-rng, modern only there, without MSI-X: its interrupt is INTx, routed
# through the bridge), and a virtio disk on the root bus (transitional, with MSI-X), whose image
# is build/disk.img (a snapshot: writes don't change it); and an xHCI controller, with a USB
# keyboard, a mouse, and a USB stick whose image is build/usb.img (a snapshot too); and a virtio
# network adapter on QEMU's user-mode network (10.0.2.0/24, its DHCP server and gateway at 10.0.2.2).
# Each machine has four processors.
DEVICES := -device pcie-root-port,id=rp0,chassis=1 -device virtio-rng-pci,bus=rp0,vectors=0 \
	-drive file=build/disk.img,if=none,id=disk0,format=raw,snapshot=on -device virtio-blk-pci,drive=disk0 \
	-netdev user,id=net0 -device virtio-net-pci,netdev=net0 \
	-device qemu-xhci,id=xhci -device usb-kbd,bus=xhci.0 -device usb-mouse,bus=xhci.0 \
	-drive file=build/usb.img,if=none,id=usbdisk,format=raw,snapshot=on -device usb-storage,bus=xhci.0,drive=usbdisk

ifeq ($(ARCH),x86_64)
QEMU ?= qemu-system-x86_64
# A virtio tablet too: the pointer, absolutely (the keyboard stays the PS/2 one).
QEMUFLAGS ?= -M q35 -smp 4 -m 256M $(DEVICES) -device virtio-tablet-pci
KVM := $(shell [ -w /dev/kvm ] && echo -enable-kvm -cpu host)
# -mcmodel=kernel: the kernel lives in the top 2 GiB of the address space (platform/x86_64/linker.ld).
CLANGFLAGS := -mcmodel=kernel
LDEMULATION := elf_x86_64
EFI_LOADER := BOOTX64.EFI
# $(call boot-media,image): QEMU's flags to boot from the image, first (as tools/boot-test.sh does):
# the BIOS would boot a disk first, and the test disk has an MBR.
boot-media = -cdrom $(1) -boot d
else ifeq ($(ARCH),aarch64)
QEMU ?= qemu-system-aarch64
# QEMU's arm virt machine, booted by UEFI (EDK2, in its flash), which passes Limine QEMU's device
# tree once there's no ACPI; with a virtio-rng on virtio-mmio too (modern, not legacy), and a
# ramfb: a framebuffer in RAM, which UEFI sets up and Limine passes on; and a virtio keyboard and
# tablet, which are its only input. (The ISO goes on a virtio disk: virt has no CD-ROM drive.)
QEMUFLAGS ?= -M virt,gic-version=3,acpi=off -cpu cortex-a72 -smp 4 -m 256M \
	-drive if=pflash,unit=0,format=raw,file=$(EDK2)/ovmf-code-aarch64.fd,readonly=on $(DEVICES) \
	-global virtio-mmio.force-legacy=false -device virtio-rng-device -device ramfb \
	-device virtio-keyboard-device -device virtio-tablet-device
KVM :=
CLANGFLAGS :=
LDEMULATION := aarch64elf
EFI_LOADER := BOOTAA64.EFI
boot-media = -drive file=$(1),if=none,id=boot,format=raw,readonly=on -device virtio-blk-pci,drive=boot,bootindex=0
else ifeq ($(ARCH),riscv64)
QEMU ?= qemu-system-riscv64
# QEMU's RISC-V virt machine, as arm's: booted by UEFI (EDK2, on OpenSBI) with QEMU's device tree,
# a virtio-rng on virtio-mmio too, a ramfb, and a virtio keyboard and tablet.
QEMUFLAGS ?= -M virt,acpi=off -cpu rv64 -smp 4 -m 256M \
	-drive if=pflash,unit=0,format=raw,file=$(EDK2)/ovmf-code-riscv64.fd,readonly=on $(DEVICES) \
	-global virtio-mmio.force-legacy=false -device virtio-rng-device -device ramfb \
	-device virtio-keyboard-device -device virtio-tablet-device
KVM :=
# RV64GC with the double-precision float ABI; medany: code and data within 2 GiB of each other,
# anywhere (the kernel is in the top 2 GiB).
CLANGFLAGS := -march=rv64gc -mabi=lp64d -mcmodel=medany
LDEMULATION := elf64lriscv
EFI_LOADER := BOOTRISCV64.EFI
boot-media = -drive file=$(1),if=none,id=boot,format=raw,readonly=on -device virtio-blk-pci,drive=boot,bootindex=0
else
$(error ARCH=$(ARCH): csos is built for x86_64, aarch64 and riscv64)
endif
export QEMU QEMUFLAGS

BIN := build/bin
OUT := build/$(ARCH)
CSOSC := $(DOTNET) $(BIN)/csosc/debug/csosc.dll
TARGET := $(ARCH)-unknown-none-elf
PLATFORM := platform/$(ARCH)
ASSEMBLIES := \
	$(BIN)/Csos.Kernel/debug/Csos.Kernel.dll \
	$(BIN)/Csos.Runtime/debug/Csos.Runtime.dll \
	$(BIN)/Csos.Unwinder/debug/Csos.Unwinder.dll \
	$(BIN)/Csos.Acpi/debug/Csos.Acpi.dll \
	$(BIN)/Csos.Fdt/debug/Csos.Fdt.dll \
	$(BIN)/Csos.CoreLib/debug/Csos.CoreLib.dll

LIMINE := build/limine
EDK2 := build/edk2-ovmf
# What booting needs downloaded first: UEFI firmware, where QEMU doesn't boot by BIOS.
FIRMWARE := $(if $(filter x86_64,$(ARCH)),,$(EDK2))
LIMINE_BRANCH := v11.x-binary
ISO := $(OUT)/csos.iso

.PHONY: all kernel iso run boot-test fault-test acpi-dump fdt-dump dump roots reachable test clean

# dotnet build tracks its own dependencies, so these targets always run it.
all:
	$(DOTNET) build csos.slnx -nologo -v q

# The kernel: C#, compiled by csosc then clang, and each of the platform's assembly files.
#
# csosc writes one module, which clang alone would compile on one core. So llvm-split cuts it
# into PARTS modules, and ThinLTO wins back the inlining across them: clang optimizes each part,
# ld.lld only indexes which functions each part should import from the others (given the
# assembly too, so it keeps what that calls, such as Main), and clang compiles each part with its
# imports, with CLANGFLAGS: the IR doesn't say which code model or ABI, so they're clang's to
# say, not ld.lld's. The parts keep copies of functions inlined everywhere, which one module
# would have deleted: each is in its own section, so --gc-sections drops them. More than 12
# parts barely helps, and each costs more work in all.
ASM := $(wildcard $(PLATFORM)/*.S)
ASM_OBJECTS := $(patsubst $(PLATFORM)/%.S,$(OUT)/%.o,$(ASM))
PARTS ?= $(shell n=$$(nproc); echo $$((n < 12 ? n : 12)))
LDFLAGS := -m $(LDEMULATION) -nostdlib -static -z max-page-size=0x1000 --eh-frame-hdr -T $(PLATFORM)/linker.ld
kernel: all
	rm -rf $(OUT)/parts
	mkdir -p $(OUT)/parts
	$(CSOSC) compile --target $(TARGET) -o $(OUT)/kernel.ll $(ASSEMBLIES)
	for source in $(ASM); do clang --target=$(TARGET) $(CLANGFLAGS) -c $$source -o $(OUT)/$$(basename $$source .S).o || exit 1; done
	llvm-split -j $(PARTS) -o $(OUT)/parts/kernel $(OUT)/kernel.ll
	seq 0 $$(($(PARTS) - 1)) | xargs -P $(PARTS) -I{} \
		clang --target=$(TARGET) -O2 $(CLANGFLAGS) -flto=thin -x ir -c $(OUT)/parts/kernel{} -o $(OUT)/parts/kernel{}.bc
	ld.lld $(LDFLAGS) --thinlto-index-only $(ASM_OBJECTS) $(OUT)/parts/kernel*.bc -o /dev/null
	seq 0 $$(($(PARTS) - 1)) | xargs -P $(PARTS) -I{} \
		clang --target=$(TARGET) -O2 $(CLANGFLAGS) -ffunction-sections -fdata-sections -x ir -c $(OUT)/parts/kernel{}.bc \
			-fthinlto-index=$(OUT)/parts/kernel{}.bc.thinlto.bc -o $(OUT)/parts/kernel{}.o
	ld.lld $(LDFLAGS) --gc-sections $(ASM_OBJECTS) $(OUT)/parts/kernel*.o -o $(OUT)/kernel.elf

# osdev0's builds of EDK2, one for each architecture QEMU emulates.
$(EDK2):
	rm -rf $(EDK2) $(EDK2).tar.gz
	mkdir -p build
	curl -fL -o $(EDK2).tar.gz https://github.com/osdev0/edk2-ovmf-stable-bins/releases/latest/download/edk2-ovmf-bins.tar.gz
	mkdir -p $(EDK2).d && tar -xzf $(EDK2).tar.gz -C $(EDK2).d && mv $(EDK2).d/edk2-ovmf-bins $(EDK2) && rm -rf $(EDK2).d $(EDK2).tar.gz

$(LIMINE)/limine:
	rm -rf $(LIMINE)
	git clone --depth=1 --branch=$(LIMINE_BRANCH) https://github.com/limine-bootloader/limine $(LIMINE)
	$(MAKE) -C $(LIMINE) CC=clang

# $(call make-iso,image,kernel command line): a bootable image of the kernel: by UEFI (and on
# x86-64, by BIOS too).
define make-iso
	rm -rf $(1).d
	mkdir -p $(1).d/boot/limine $(1).d/EFI/BOOT
	cp $(OUT)/kernel.elf $(1).d/boot/
	sed 's|^\(    path: .*\)$$|\1\n    cmdline: $(2)|' platform/limine.conf > $(1).d/boot/limine/limine.conf
	cp $(LIMINE)/limine-bios.sys $(LIMINE)/limine-bios-cd.bin $(LIMINE)/limine-uefi-cd.bin $(1).d/boot/limine/
	cp $(LIMINE)/$(EFI_LOADER) $(1).d/EFI/BOOT/
	xorriso -as mkisofs -quiet -R -r -J -b boot/limine/limine-bios-cd.bin -no-emul-boot -boot-load-size 4 -boot-info-table \
		-hfsplus -apm-block-size 2048 --efi-boot boot/limine/limine-uefi-cd.bin -efi-boot-part --efi-boot-image \
		--protective-msdos-label $(1).d -o $(1)
	$(if $(filter x86_64,$(ARCH)),$(LIMINE)/limine bios-install $(1))
endef

iso: kernel $(LIMINE)/limine build/disk.img build/usb.img
	$(call make-iso,$(ISO),)

# The test disk: 1 MiB, starting with a line that says what it is, in its MBR's boot code; and
# two partitions: a Linux one at sector 64 (960 sectors), and a FAT32 one at 1024 (1024 sectors).
build/disk.img:
	mkdir -p build
	printf 'csos test disk\n' > $@
	truncate -s 1M $@
	printf '\0\0\0\0\203\0\0\0\100\0\0\0\300\003\0\0\0\0\0\0\014\0\0\0\0\004\0\0\0\004\0\0' \
		| dd of=$@ bs=1 seek=446 conv=notrunc status=none
	printf '\125\252' | dd of=$@ bs=1 seek=510 conv=notrunc status=none

# The USB stick: 4 MiB, starting with a line that says what it is; and a FAT32 partition at
# sector 2048 (6144 sectors).
build/usb.img:
	mkdir -p build
	printf 'csos usb stick\n' > $@
	truncate -s 4M $@
	printf '\0\0\0\0\014\0\0\0\0\010\0\0\0\030\0\0' | dd of=$@ bs=1 seek=446 conv=notrunc status=none
	printf '\125\252' | dd of=$@ bs=1 seek=510 conv=notrunc status=none

run: iso $(FIRMWARE)
	$(QEMU) $(QEMUFLAGS) $(KVM) $(call boot-media,$(ISO)) -serial stdio

# QEMU's microvm: no PCI, virtio devices on memory-mapped registers (version 2, not legacy),
# booted by its SeaBIOS from the image as a read-only virtio disk; with the test disk too, and a
# virtio network adapter.
MICROVM_BIOS ?= $(firstword $(wildcard /usr/share/qemu/bios-microvm.bin /usr/share/seabios/bios-microvm.bin))
MICROVMFLAGS := -M microvm,acpi=on,pit=on,pic=on,rtc=on -m 256M -bios $(MICROVM_BIOS) -global virtio-mmio.force-legacy=false \
	-drive file=$(ISO),if=none,id=boot,format=raw,readonly=on -device virtio-blk-device,drive=boot,bootindex=0 \
	-drive file=build/disk.img,if=none,id=disk0,format=raw,snapshot=on -device virtio-blk-device,drive=disk0 \
	-device virtio-rng-device -netdev user,id=net0 -device virtio-net-device,netdev=net0

# On x86-64, boots it three times: as it is; with noapic on the command line (the 8259 PICs,
# the PIT as the clock, and virtio polled); and on microvm (virtio over MMIO). On arm and RISC-V,
# once, on virt (with TCG, so it's given longer).
ifeq ($(ARCH),x86_64)
boot-test: iso $(FIRMWARE)
	tools/boot-test.sh $(ISO) "csos: boot ok"
	$(call make-iso,$(OUT)/csos-noapic.iso,noapic)
	tools/boot-test.sh $(OUT)/csos-noapic.iso "csos: boot ok"
	QEMUFLAGS="$(MICROVMFLAGS)" tools/boot-test.sh $(ISO) "csos: boot ok"
else
boot-test: iso $(FIRMWARE)
	tools/boot-test.sh $(ISO) "csos: boot ok" 120
endif

# Boots with test=page-fault, then test=stack-overflow, on the command line: the kernel faults
# on purpose, and must stop with a backtrace.
# (arm boots under TCG, so it's given longer.)
BOOT_TIMEOUT := $(if $(filter x86_64,$(ARCH)),30,120)
fault-test: kernel $(LIMINE)/limine build/disk.img build/usb.img $(FIRMWARE)
	$(call make-iso,$(OUT)/csos-page-fault.iso,test=page-fault)
	tools/boot-test.sh $(OUT)/csos-page-fault.iso "csos: backtrace:" $(BOOT_TIMEOUT)
	$(call make-iso,$(OUT)/csos-stack-overflow.iso,test=stack-overflow)
	tools/boot-test.sh $(OUT)/csos-stack-overflow.iso "csos: backtrace:" $(BOOT_TIMEOUT)

# Boots with acpi-dump on the command line, and saves the ACPI tables QEMU gives the machine
# in src/Csos.Acpi.Tests/Tables/, for Csos.Acpi's tests: q35 (with QEMUFLAGS), and the older pc.
acpi-dump: kernel $(LIMINE)/limine
	$(call make-iso,$(OUT)/csos-acpi-dump.iso,acpi-dump)
	rm -rf src/Csos.Acpi.Tests/Tables/qemu-q35 src/Csos.Acpi.Tests/Tables/qemu-pc
	tools/dump-acpi.sh $(OUT)/csos-acpi-dump.iso src/Csos.Acpi.Tests/Tables/qemu-q35
	QEMUFLAGS="-M pc -m 256M" tools/dump-acpi.sh $(OUT)/csos-acpi-dump.iso src/Csos.Acpi.Tests/Tables/qemu-pc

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
