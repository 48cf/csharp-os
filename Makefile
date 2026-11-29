# make        build everything (csosc and the IL of everything under src/)
# make kernel  ... and compile the kernel to build/kernel.ll and, with clang, build/kernel.o
# make dump   ... and print what csosc reads from the kernel, runtime and core library
# make roots  ... and list the [UnmanagedCallersOnly] methods csosc starts compiling from
# make reachable  ... and list every method csosc would compile, and what reached it
# make test   run csosc's tests (needs LLVM's opt and lli on PATH)
# make clean  remove build/

DOTNET ?= dotnet
BIN := build/bin
CSOSC := $(DOTNET) $(BIN)/csosc/debug/csosc.dll
TARGET ?= x86_64-unknown-none-elf
ASSEMBLIES := \
	$(BIN)/Csos.Kernel/debug/Csos.Kernel.dll \
	$(BIN)/Csos.Runtime/debug/Csos.Runtime.dll \
	$(BIN)/Csos.CoreLib/debug/Csos.CoreLib.dll

.PHONY: all kernel dump roots reachable test clean

# dotnet build tracks its own dependencies, so these targets always run it.
all:
	$(DOTNET) build csos.slnx -nologo -v q

kernel: all
	$(CSOSC) compile --target $(TARGET) -o build/kernel.ll $(ASSEMBLIES)
	clang --target=$(TARGET) -O2 -c build/kernel.ll -o build/kernel.o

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
