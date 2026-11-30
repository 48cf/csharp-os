# csos

An operating system written in C#, compiled ahead of time to native code through LLVM IR.

## Layout

- `csosc/`: the compiler. It reads the IL that Roslyn produced and will emit LLVM IR. It runs on
  the build machine, on .NET.
  - `TypeSystem/`: loads the assemblies and resolves references between them; one `TypeDesc`,
    `MethodDesc` or `FieldDesc` per type, method or field
  - `Compilation/`: finds the `[UnmanagedCallersOnly]` methods compilation starts from, and
    everything reachable from them (only reachable code gets compiled)
  - `CodeGen/`: compiles the reachable methods' IL to LLVM IR (`MethodCompiler`), and maps .NET
    types to LLVM ones (`TypeLowering`); `Target` is the triple and data layout. `Preinitializer`
    runs static constructors at compile time where nothing could tell, so their results are the
    statics' initial values; `csosc reachable` says which ones it couldn't run, and why
  - `IL/`: decodes IL into instructions
  - `LLVM/`: a typed model of LLVM IR (types, constants, globals, functions, blocks,
    instructions) that code generation builds, and `ModuleWriter`, the one place that writes it
    out as `.ll` text
  - `AssemblyDumper.cs`: `csosc dump`, which prints an assembly's types, fields, methods and IL
- `src/`: everything that runs on csos, and tests of it that run on the build machine. What runs
  on csos is compiled to IL against `Csos.CoreLib` instead of the .NET framework
  (`src/Directory.Build.props`):
  - `Csos.CoreLib`: the core library: `System.Object` and the primitive types (with `Equals`,
    `GetHashCode`, `ToString` and number formatting), `String` (concatenation, interpolation,
    `string.Format`, searching and slicing; ordinal and ASCII-only, there are no cultures),
    exceptions, delegates, nullable value types, tuples, enums (with their names), `Span<T>`,
    `List<T>`, `Dictionary<TKey, TValue>` and comparers; tasks (`Task`, `Task<T>`,
    `TaskCompletionSource`, and what async methods are built with), cancellation tokens and
    `SynchronizationContext`
  - `Csos.Runtime`: what compiled code calls into: the garbage-collected heap (`Heap`, `GC`),
    allocation, type checks, throwing exceptions and the personality routine that dispatches
    them, `memcpy` and friends; and `Csos.Hardware`,
    the CPU's instructions as inline assembly (`Cpu`, for every architecture; `X64`: port I/O,
    control registers, MSRs; `Arm64`: system registers, barriers, TLB maintenance; `RiscV`:
    S-mode's CSRs, TLB maintenance and the SBI)
  - `Csos.Unwinder`: the `_Unwind_*` functions exceptions are thrown with, for the kernel: it walks
    the stack with the unwind tables (`.eh_frame`) LLVM writes for every function
  - `Csos.Acpi`: ACPI's namespace and the AML interpreter that builds it from the DSDT and
    SSDTs and runs its methods. It reaches hardware only through `IAcpiHost`, so its tests run it
    on the build machine
  - `Csos.Acpi.Tests`: Csos.Acpi's tests, the one project here that runs on .NET (its own
    `Directory.Build.props` opts out of building against Csos.CoreLib). Csos.Acpi's sources are
    compiled for .NET and run on tables ACPICA's `iasl` compiles from ASL in the tests, and on
    QEMU's own tables (`Tables/`, from `make acpi-dump`)
  - `Csos.Fdt`: device trees: reading the flattened form (a DTB) firmware describes the machine
    with, its nodes and properties, the registers a node decodes (translated through its buses'
    `ranges`), and where its interrupts go (`interrupt-parent`, `interrupts-extended`, and
    nexuses' `interrupt-map`, which is how PCI's INTx are wired). Like Csos.Acpi, it reaches no
    hardware
  - `Csos.Fdt.Tests`: Csos.Fdt's tests, on .NET too: on trees `dtc` compiles from source in the
    tests, and on QEMU's arm `virt` machine's (`Trees/`, from `make fdt-dump`)
  - `Csos.Kernel`: the kernel: the Limine boot protocol (`Boot/`), its log (`Log`: written out by
    whichever UART is the console, `Uart16550` or `Pl011`, once one is), drivers (`Drivers/`), memory
    (`Memory/`: physical memory by 4 KiB frame (`PhysicalMemory`), page tables (`Paging`, in each architecture's format: `X64PageTables`, `ArmPageTables`, for the upper half, and `RiscVPageTables`),
    the kernel's own address space (`KernelAddressSpace`), and the heap `new` allocates from
    (`KernelHeap`), which gets frames mapped as it grows), ACPI's tables (`Acpi/`: finding them,
    the MADT and the MCFG, and loading the namespace with the hardware behind `IAcpiHost`), the device tree and drivers' binding to it (`Devices/`), the firmware's flattened device tree, where it gives one (`Fdt/`: its devices, `FdtDevices`), PCI
    (`Pci/`: enumerating functions through ECAM), traps (`Traps/`: how each architecture's CPU enters the kernel: x86-64's
    GDT, TSS and IDT, AArch64's exception vectors, RISC-V's trap vector; and backtraces),
    interrupts (`Interrupts/`: `IrqPin`s and the controllers they're the pins of: the local and
    I/O APICs, the 8259 PICs where there are no APICs, the GICv3, the PLIC), drivers for the
    clock, the UARTs and the PS/2 keyboard and mouse, and time and the event loop async code
    runs on (`Tasks/`).
    `Acpi/` also puts the namespace's devices in the device tree; `Pci/` has message-signaled
    interrupts too; `Drivers/Virtio/` is virtio's transports (PCI, MMIO), virtqueues, and the drivers
    for its entropy and block devices
- `platform/`: what isn't C#, for each architecture: the entry stub that turns floating point
  on, switches to the kernel's own stack and tells `Main` where the kernel's sections are
  (`entry.S`), the linker script, the interrupt stubs (`interrupts.S` on x86-64; on AArch64,
  the exception vector table, `vectors.S`; on RISC-V, the trap vector, `traps.S`); and Limine's
  configuration (`limine.conf`)
- `tools/boot-test.sh`: boots an image in QEMU without a display and waits for a line on the serial port
- `tools/dump-acpi.sh`: takes the ACPI tables a kernel booted with `acpi-dump` prints out of its log
- `csosc.Tests/`: csosc's tests. Test programs are C# compiled in memory against Csos.CoreLib's
  sources; the LLVM tests check csosc's output with LLVM's `opt` and run it with `lli`. Exception
  tests also build it into a static Linux executable with Csos.Unwinder, the way the kernel is
  built, and run that: for the host, and for aarch64 and riscv64 (under QEMU's user mode,
  `qemu-aarch64` and `qemu-riscv64`, on a host of another architecture)

## Pipeline

    src/**/*.cs --Roslyn--> *.dll (IL) --csosc--> LLVM IR --clang--> kernel.o --ld.lld--> kernel.elf --Limine--> boots

csosc handles integers, floats, pointers, structs (with `[StructLayout]` and `[FieldOffset]`),
static fields and static constructors, objects, virtual and interface calls, casts, boxing,
arrays, string literals, generics, exceptions, delegates, `stackalloc`, locals, branches and switches so far; it reports
what it doesn't support yet.

Exceptions unwind the way C++'s do with LLVM, as the Itanium C++ ABI says. Throwing calls
`_Unwind_RaiseException`, which walks the stack twice: first asking each frame's personality
routine (`Csos.Runtime.Exceptions`) whether it catches the exception, then unwinding to the
frame that does. Calls inside a `try` block are invokes, whose landing pad does .NET's dispatch:
catch clauses by type, filters, `finally` and fault blocks. Where .NET's instructions throw
(using null, dividing by zero, indexing out of range, a failed cast, ...), compiled code checks
and calls a throw helper. Under lli, the host's libgcc does the unwinding; in the kernel,
`Csos.Unwinder` does, with the unwind tables the linker script keeps (on x86-64, AArch64 and
RISC-V). An
exception nothing catches goes to `Exceptions.UnhandledExceptionHandler`: the kernel prints its
message and halts. Unlike .NET, a filter runs in the second phase, after the
`finally` blocks inside its `try` block (so those have run even if nothing catches the
exception), and a static constructor that throws isn't remembered as failed (no
`TypeInitializationException`).

An `extern` method with `[Csos.Hardware.InlineAssembly(architecture, assembly, constraints)]`
is LLVM inline assembly, emitted wherever it's called: that's how `Csos.Hardware` has the CPU's
instructions, and how Csos.Unwinder saves and restores registers, without csosc knowing either.
A method can have one for each architecture, and calls become the one for the target:
`Csos.Hardware.Cpu` is what every architecture has (halting, masking interrupts, breakpoints),
each as that architecture's instruction; what only one has is in its own namespace
(`Csos.Hardware.X64`: port I/O, control registers, MSRs). Calling one that has none for the
target is an error, unless it's in a branch on `Csos.Hardware.Arch` that isn't taken there.

Some core library methods are intrinsics csosc writes itself (`Unsafe`, `MemoryMarshal`,
`RuntimeHelpers`), and some decisions it makes at compile time, knowing each instantiation's
type arguments: `EqualityComparer<T>.Default` compares with `IEquatable<T>` when `T` implements
it, so values aren't boxed, and generic code comparing a `T` with null doesn't box it either.
`String`'s constructors are static `Ctor` methods, since a string is allocated at its length.
`ValueType.Equals` compares a struct's bits (.NET compares its fields): structs used as keys
should implement `IEquatable<T>`. Floating-point numbers print with up to 15 (or 7) significant
digits, not always .NET's shortest round-trip text. `Nullable<T>` boxes as .NET's does (no
value is null, a value is the boxed `T`), and each enum's `TypeInfo` lists its members, for
`Enum.ToString()`.

Generic code gets compiled once per instantiation it's used with: `List<int>` and `List<Thread>`
each get their own methods, layout, statics and `TypeInfo`, so calls through a `T` are direct
calls (no boxing for structs). Not yet: generic virtual methods, static virtual interface
members, variance (`IEnumerable<string>` isn't an `IEnumerable<object>`), and arrays as
`IEnumerable<T>` (C# allows the conversion, but calls through it trap).

A delegate is a function pointer and the first argument it's called with (`System.Delegate`'s
`_methodPtr` and `_target`). C# declares a delegate type's constructor and `Invoke` without
bodies, so csosc writes them: `new D(target, &Method)` becomes an object with those two fields
(a static method gets a stub that drops the target; a value type's method, one that unboxes it),
and `Invoke` calls `_methodPtr(_target, ...)`, or each delegate in turn for one made with `+=`
(`Delegate.Combine`, in C#). Lambdas and closures are just that: methods of classes Roslyn
generates. Not yet: `BeginInvoke` and `EndInvoke`, and variance in casts (a `Func<string>` is a `Func<object>` to C#,
but not to `is` and casts).

Roslyn compiles an async method to a state machine, so csosc compiles it like any other code:
what's left is the core library's types Roslyn calls (`AsyncTaskMethodBuilder` and friends,
awaiters, `Task`). The state machine starts on its caller's stack and is boxed the first time
it awaits something unfinished. There are no threads, so a task never runs anything itself:
continuations run right away, on the stack of whatever completes the task. Nothing can block,
so there's no `Task.Wait`, and `Result` of an unfinished task throws. `Task.Yield` posts to
`SynchronizationContext.Current`, and so does an exception an `async void` method doesn't
catch. An async method that throws `OperationCanceledException` is canceled, not faulted. Tasks
and cancellation tokens aren't thread-safe. Not yet: `ValueTask`, `ConfigureAwait`, async
iterators, `AggregateException` (so no `Task.Exception`; `WhenAll` faults with the first
exception).

In the kernel, async code runs on `EventLoop`, which is also the `SynchronizationContext`: it
runs what's posted to it and what interrupts have signaled, and halts when there's nothing to
do. An interrupt handler can't touch tasks (or allocate), so a driver's handler raises an
`InterruptSignal`, and the loop runs the signal's callback, which completes the tasks waiting
on the driver:

    char c = await Keyboard.ReadAsync(cancellationToken);
    await Clock.Delay(50);

Every object starts with a pointer to its type's `TypeInfo` (`src/Csos.Runtime/TypeInfo.cs`):
base type, size, interface map, where its objects hold references (`GCInfo`), name (what
`Object.ToString()` returns by default) and vtable.
Allocation, type checks and interface dispatch are C# in `Csos.Runtime.Objects` and
`Csos.Runtime.Arrays`, which csosc calls by name.

Objects live in a garbage-collected heap (`Csos.Runtime.Heap`): reserved address space that its
owner backs with memory as it grows (in the kernel, `KernelHeap` maps frames into it), cut into
16 KiB spans. A span holds small objects of one size class (16 bytes to 4 KiB), or is part of a
large object. The collector (`Csos.Runtime.GC`) is mark-sweep and never moves objects. It marks
from the static fields that hold references, which csosc lists in a table, and from the stack,
which it scans conservatively, after saving the registers on it: any word that points into an
object keeps that object alive. From those roots it follows references precisely, with each
type's `GCInfo`. It collects when allocating, once the heap has grown by as much as was alive
after the last collection (or 4 MiB, at least), and when the heap is full. Not yet: finalizers,
weak references, and more than one thread. An object only a pointer (rather than a reference)
points to isn't kept alive.

Devices' interrupts come through the I/O APIC, which the MADT describes (with how the ISA
IRQs are wired to it), to the local APIC; the 8259 PICs are masked, unless there's no MADT (or
the command line says `noapic`). Each interrupt line is an `IrqPin`: an I/O APIC input, or an
8259 IRQ. The controllers know nothing of the firmware: ACPI's side (`Acpi/GlobalIrqs`) starts
the ones the MADT describes, numbers their pins as GSIs, and says where each ISA IRQ comes in
(`IsaIrqs`); a device's `IrqResource` is already the pin, whichever firmware described it. A
driver configures the pin (trigger mode, polarity) and subscribes a handler to it:

    irq.Pin.Configure(irq.Configuration);   // a device's IrqResource: its Pin, and how it signals
    using var subscription = irq.Pin.Subscribe("ps2-keyboard", () => ReadScanCode() ? IrqResult.Handled : IrqResult.NotMine);

Handlers run in the interrupt (so they mustn't allocate) and say whether it was their
device's, so several can share a line; then the pin sends the controller its end of interrupt.
A line that keeps interrupting with nobody handling it (100 times in a row) is masked, until
someone new subscribes or a handler calls `subscription.Kick()`. The controllers only implement
programming, masking and acknowledging a line. Time is `Clock`'s: ticks, `Delay`s and busy
waits, which a clock source for each architecture drives. On x86-64, it's `PcClock`: the local APIC's timer, at
100 Hz, its rate measured against the PIT's at boot (if the PIT's interrupt doesn't come on
the GSI the MADT says, the I/O APIC's pin 2 is tried: QEMU's microvm wires it there without saying). The kernel maps ACPI tables and device registers into the direct map as it needs them
(`KernelAddressSpace.MapPhysical`; registers uncached). Only one processor runs, so far: the
others the MADT lists aren't started.

Devices form a tree (`DeviceTree`): each is found by the bus it's on, whose device is its
parent, and lists the resources it decodes (memory and I/O port ranges, interrupts; a bridge's
windows). A driver says which devices it matches (`Driver<PciFunction>` is only offered PCI
functions; a device the firmware describes answers `HasId` for its ACPI `_HID` and `_CID`s or
its device tree `compatible` strings, so a driver names both without knowing which it came
from), and the first
registered one that matches a device starts it, asynchronously, on the event loop: a device
added gets a driver that's registered, and a driver registered gets the devices already there.
A driver whose start throws leaves its device failed; the rest carry on.

The tree is the ACPI namespace's devices (and processors) that `_STA` says are there, each
under the device of the scope it's in, with the IDs (`_HID`, `_CID`, `_UID`) drivers match and
the resources its `_CRS` lists. A PCI host bridge's (`PNP0A08`, `PNP0A03`) buses are scanned
where it is in the tree, through ECAM, PCI Express's memory-mapped configuration space, which
the MCFG locates (for the bridge's `_SEG` and `_BBN`): depth first, through PCI-to-PCI bridges,
as the firmware numbered the buses. Each function's BARs are sized (with decoding and
interrupts off meanwhile), and its capabilities listed. A function's ACPI companion is the
device in its bridge's scope with its `_ADR`, and the companion's own devices go under the
function: QEMU's keyboard, serial port and RTC are under its ISA bridge. An ECAM region no
host bridge claims (or every region, without ACPI) gets a host bridge of its own. The PS/2
keyboard driver binds to the `PNP0303` device, and takes its ports and IRQ from it (without
one, there's no keyboard: nothing's probed for); the PS/2 mouse driver binds to the `PNP0F13` device (the
controller's second port, with a wheel if the mouse says it's an IntelliMouse), and
`Mouse.ReadAsync` gives what it does (`MouseEvent`: movement, wheel, buttons). `make run` and `make boot-test` give QEMU a PCI Express root port
with a virtio device behind it, so there's a bridge to go through. A function's interrupt pin
(INTx) is routed by the routing table (`_PRT`) of the nearest bridge above it that has one,
swizzled through those that don't (device d's pin p is its bridge's pin (p + d) mod 4): to a
GSI, or to an interrupt link device (`PNP0C0F`), whose `_CRS` says where it's routed (one
that's disabled is routed, with `_SRS`, to the first interrupt its `_PRS` offers). The 8259s'
lines can be level-triggered for it (the ELCR). The route is among the function's resources,
and its `LegacyInterrupt`. Scanning PCI knows nothing of ACPI or the device tree: what the
firmware says about a bus (companions, routing) comes from the `PciBusFirmware` that whatever
describes its host bridge gives (`AcpiPciBus`, `FdtPciBus`). Not yet: assigning resources the
firmware didn't.

Where the firmware gives a device tree (on AArch64), the kernel's tree is built from it rather
than from ACPI (`FdtDevices.Enumerate`): each node of the root's that's compatible with
something and enabled is an `FdtDevice`, which drivers match by its `compatible` strings, and
so are those on simple buses among them (`simple-bus`). Its resources are its registers,
translated through its buses' `ranges`, and its interrupts, resolved through the interrupt tree
to the pins of their controller's driver. A `pci-host-ecam-generic` node is a PCI host bridge:
its ECAM (`reg`) for its buses (`bus-range`) is scanned as ACPI's are, its windows are its
`ranges`, and its functions' INTx are swizzled through bridges up to it, then mapped through
its `interrupt-map`. `virtio,mmio` nodes are virtio-mmio devices, as `LNRO0005` is in ACPI.

A PCI function can interrupt with messages instead of a line (`MessageSignaledInterrupts`):
MSI-X (an entry per message in a table in one of its BARs, each with its own mask) or MSI (one
message, in its capability). Each message is an `IrqPin`, which drivers configure and
subscribe to like any other; its address and data come from the interrupt controller that
takes messages (`IMessageInterruptController`: on x86-64, the local APIC, with a vector of its
own), so there are none with the 8259s, nor yet on AArch64 and RISC-V (no ITS or IMSIC). Memory a device reads and writes is a `DmaBuffer`: physically contiguous frames
outside the garbage-collected heap, freed by `Dispose`.

Virtio devices (`Drivers/Virtio/`) are reached through a `VirtioTransport`: over PCI (virtio 1.x's
capabilities, pointing into the function's BARs; an MSI-X vector per queue, or else the
function's INTx, shared by the queues, with the ISR status saying whether it was the device's) or over
memory-mapped registers (virtio-mmio version 2, devices the ACPI namespace describes as
`LNRO0005`, with one interrupt for all their queues). `VirtioDevice` does what's the same for
every device: resetting it, agreeing on features (VERSION_1 always: legacy devices aren't
supported), and setting up its queues. A `Virtqueue` is a split virtqueue: `SubmitAsync` takes
a chain of buffers (the ones the device reads, then the ones it writes) and completes, on the
event loop, with how many bytes the device wrote, once it's put the chain in the used ring;
without an interrupt, the queue is polled every tick. A `VirtioDriver` names
its device type, the features it wants and how many queues; the drivers are virtio-rng
(`VirtioEntropySource.ReadAsync`) and virtio-blk (`VirtioBlockDevice`: reading and writing
sectors, flushing). QEMU's machines get a virtio-blk disk, `build/disk.img` (a snapshot, so
writes don't change it); `make boot-test` also boots
QEMU's microvm, where there's no PCI and the virtio devices are memory-mapped. Not yet: packed
virtqueues, indirect descriptors, event index notification suppression, and virtio-net.

ACPI describes most of the machine in AML, bytecode in the DSDT and SSDTs: devices, their
resources and how to drive their power and configuration, often as methods that read
hardware registers. `Csos.Acpi.AmlInterpreter` loads a table by running its top-level code,
which makes the namespace's objects; a method's code is kept and parsed only when it runs
(how many arguments a call has depends on the method, so AML can't be parsed ahead). It
implements the whole of AML's language but loading tables at runtime (`Load`, `LoadTable`)
and `DataRegion`: integers 32 or 64 bits wide as the DSDT's revision says, strings, buffers,
packages (names in them are references, resolved when used), references (`RefOf`, `Index`,
and arguments that hold them, which are stored through), Store's implicit conversions, buffer
fields, and operation region fields in system memory, I/O and PCI configuration space
(found through the device's `_ADR`, its host bridge's `_SEG` and `_BBN`, and the bridges
between), with their access widths and update rules, index fields and bank fields. Objects
a method makes go when it returns. There's one thread, so mutexes always succeed and a Wait
nobody signaled times out. `_OSI` says yes to the Windows versions. Code that fails while a
table loads is skipped, up to the innermost scope, method or block around it, and the rest
loads. Once the tables are loaded, the kernel tells the firmware the interrupt model (`\_PIC`)
and initializes the devices as ACPI says: `_REG` for the address spaces that are always
there, then `_INI`, parents first, skipping devices that aren't there. Resource templates
(`_CRS`) are decoded by `AcpiResources`. `make acpi-dump` boots the kernel to print QEMU's
tables, which the tests run.

Each interrupt vector's stub (`platform/x86_64/interrupts.S`) saves the interrupted code's
registers, and its SSE state, which compiled C# uses too, and calls `Idt.Dispatch`, which calls
the handler registered for the vector (a delegate). A handler mustn't allocate, since it may
have interrupted an allocation: the heap fails fast if one does. The collector disables
interrupts while it runs. A CPU exception without a handler stops the kernel with its
registers and a backtrace (return addresses, for `llvm-symbolizer --obj=build/$ARCH/kernel.elf`): the
stub's unwind information describes the interrupted code's registers, so the unwinder walks
from the handler into the code that faulted. Double faults, NMIs and machine checks get stacks
of their own, and the boot stack has an unmapped guard page below it, so a stack overflow is a
double fault rather than corrupted memory. Faults in compiled C# aren't .NET exceptions:
compiled code checks for null and division by zero before it gets that far.

On AArch64, every exception comes through the vector table (`platform/aarch64/vectors.S`) to
`ExceptionVectors.Dispatch`, which gets the interrupted code's registers, ELR, SPSR, ESR and FAR
(and the stub saves its FP/SIMD registers too). The kernel runs on SP_EL0, so taking an
exception switches to SP_EL1, a stack of exceptions' own: overflowing the boot stack into its
guard page is a data abort that can still be reported. A synchronous exception nothing handles
(an abort, an undefined instruction, a trap's `brk #1`), or an SError, stops the kernel with
what ESR says, the registers and a backtrace, which the stub's unwind information walks into the
faulting code as on x86-64 (its return address's column is the PC, saved as ELR). A breakpoint
(`brk #0`) goes to `ExceptionVectors.BreakpointHandler`, then on past the `brk`. IRQs and FIQs
come in through entries of their own, and go to the machine's interrupt controller
(`IArmInterruptController`: `HandleIrq`, `HandleFiq`), which acknowledges the interrupt and
raises its line's `IrqPin`, as x86-64's vectors do. FIQs are interrupts like IRQs (a GICv3's
Group 0, and on Apple's machines the timers and the fast IPIs), not faults: one nobody claims is
just over, unless they keep coming. Both are masked and unmasked together.

The interrupt controller is a GICv3 (`GicV3`), which the device tree's `arm,gic-v3` node
locates (`FdtInterruptControllers` finds the controllers and starts them with what they need): its distributor (SPIs), this processor's redistributor (SGIs and PPIs, the timers'
among them) and its CPU interface, the ICC_* system registers. Each INTID is an `IrqPin`.
Interrupts are Group 1, acknowledged and finished through `ICC_IAR1_EL1` and `ICC_EOIR1_EL1`;
Group 0 ones (FIQs, with one security state, as on QEMU's virt) through their own registers. A
device tree interrupt goes to its controller's translator (`IFdtInterruptController`,
registered with `FdtDevices`), which turns its specifier, in the controller's binding's format,
into a pin and how to configure it. The clock is
the generic timer's virtual timer (at EL2, under VHE, the EL2 virtual timer), on the
interrupt the device tree's `arm,armv8-timer` node gives it, at the rate `CNTFRQ_EL0` says.

On RISC-V, every trap comes through the trap vector (`platform/riscv64/traps.S`, `stvec`) to
`TrapVectors.Dispatch`, with the interrupted code's registers, `sepc`, `sstatus`, `scause` and
`stval`. Traps switch to a stack of their own: `sscratch` holds its top, which entry swaps with
`sp` (and is 0 while a trap is handled, so a fault in a handler stays on that stack). An
exception stops the kernel with what `scause` says, the registers and a backtrace (the trap
entry's CFI has the PC in column 64, saved as `sepc`). An interrupt goes to the boot hart's
local interrupt controller (`RiscVLocalInterrupts`, the device tree's `riscv,cpu-intc`), whose
pins are the causes: the timer's (5) and the external interrupt (9), which the PLIC (`Plic`)
is subscribed to: it claims each source pending and raises its pin, whose end of interrupt
completes it, in the boot hart's S-mode context (the one of its `interrupts-extended` that goes
to cause 9). Entries OpenSBI marks as all ones (the M-mode contexts it keeps) are no interrupt.
The clock is the SBI's timer (`set_timer`), at the device tree's `timebase-frequency`. Paging
is Sv48's, as the bootloader leaves it; memory types are the machine's PMAs (Svpbmt isn't used yet).

Native code (boot code, interrupt stubs, C) enters the program through `[UnmanagedCallersOnly]`
methods. Each is exported under its `EntryPoint`, or, without one, under `Namespace.Type.Method`
(nested types joined by dots too). Two methods exported under the same name are an error. The
other way, an `extern` method with `[DllImport("*")]` is a function defined outside C#, for the
linker to find: in C under lli, in assembly, or exported by another csos assembly.

## Building

Needs the .NET 10 SDK, LLVM (clang, ld.lld, and `opt` and `lli` for the tests), ACPICA's tools
(`iasl` for the tests, `acpixtract` for `make acpi-dump`), QEMU's user mode for aarch64 and
riscv64 for the tests, and xorriso and QEMU to boot (with its SeaBIOS for microvm,
`bios-microvm.bin`, for `make boot-test`; for arm, `qemu-system-aarch64`; for RISC-V,
`qemu-system-riscv64` and OpenSBI). The first `make iso` downloads Limine's binary release
into `build/limine`, and the first arm or RISC-V boot EDK2's UEFI firmware (osdev0's stable
builds) into `build/edk2-ovmf`.

`ARCH` says which architecture the kernel is built and booted for: `x86_64` (the default),
`aarch64` or `riscv64`, as in `make ARCH=aarch64 run`. On arm and RISC-V, QEMU's `virt` machine
boots it by UEFI, which passes the kernel QEMU's device tree. It boots the way it does on
x86-64, with the UART the device tree's `/chosen` names as its console (a PL011 on arm, a
memory-mapped 16550 on RISC-V; what's logged before the kernel finds it waits for it): virtio
over PCI (INTx, so far: no MSIs) and over virtio-mmio, and the framebuffer of QEMU's ramfb,
which UEFI sets up; but no keyboard or mouse.

    make        # build csosc and the IL under build/bin/
    make kernel # compile and link the kernel: build/$ARCH/kernel.ll, build/$ARCH/kernel.elf
    make run    # boot it in QEMU (the serial port on stdio; what you type in its window comes out there)
    make boot-test  # boot it without a display, and check it gets to "csos: boot ok" (with APICs, without, and on microvm; on arm and RISC-V, on virt)
                    # (QEMUFLAGS overrides QEMU's machine and devices for both)
    make fault-test # boot it to fault on purpose (a page fault, a stack overflow), and check it stops with a backtrace
    make dump   # print the kernel's, runtime's and core library's IL
    make roots  # list the [UnmanagedCallersOnly] methods and the symbols they're exported as
    make reachable  # list every method csosc would compile, and what reached it
    make acpi-dump  # boot it to dump QEMU's ACPI tables (q35 and pc) into src/Csos.Acpi.Tests/Tables/
    make fdt-dump   # dump the device tree of QEMU's arm virt machine into src/Csos.Fdt.Tests/Trees/
    make test   # run csosc's tests, Csos.Acpi's and Csos.Fdt's

The .NET code analyzers run in every build: their recommended rules, less those
`analyzers/build.globalconfig` turns off as not fitting (with why), and the collection
expression style `.editorconfig` asks for. Editors (VS Code's C# extension, through the
design-time builds it loads the projects with) show every rule the analyzers have, in every
project, as warnings; so does `dotnet build -p:CsosAllAnalyzers=true`.
