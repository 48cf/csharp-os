# make        build everything (csosc and the IL of everything under src/)
# make dump   ... and print what csosc reads from the kernel, runtime and core library
# make roots  ... and list the [UnmanagedCallersOnly] methods csosc starts compiling from
# make clean  remove build/

DOTNET ?= dotnet
BIN := build/bin
CSOSC := $(DOTNET) $(BIN)/csosc/debug/csosc.dll
ASSEMBLIES := \
	$(BIN)/Csos.Kernel/debug/Csos.Kernel.dll \
	$(BIN)/Csos.Runtime/debug/Csos.Runtime.dll \
	$(BIN)/Csos.CoreLib/debug/Csos.CoreLib.dll

.PHONY: all dump roots clean

# dotnet build tracks its own dependencies, so these targets always run it.
all:
	$(DOTNET) build csos.slnx -nologo -v q

dump: all
	$(CSOSC) dump $(ASSEMBLIES)

roots: all
	$(CSOSC) roots $(ASSEMBLIES)

clean:
	rm -rf build
