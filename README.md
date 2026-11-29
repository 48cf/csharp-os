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
- `src/`: everything that runs on csos. It's compiled to IL against `Csos.CoreLib` instead of the
  .NET framework (`src/Directory.Build.props`):
  - `Csos.CoreLib`: the core library (`System.Object`, primitive types, `String`, `Array`, attributes)
  - `Csos.Runtime`: what compiled code calls into: allocation, type checks, `memcpy` and friends;
    and `Csos.Hardware`, the CPU's instructions as intrinsics (port I/O, `hlt`, control registers)
  - `Csos.Kernel`: the kernel: the Limine boot protocol (`Boot/`), drivers (`Drivers/`), memory (`Memory/`: the heap `new` allocates from)
- `platform/x86_64/`: what isn't C#: the entry stub that turns on SSE (`entry.S`), the linker
  script and Limine's configuration
- `tools/boot-test.sh`: boots an image in QEMU without a display and waits for a line on the serial port
- `csosc.Tests/`: csosc's tests. Test programs are C# compiled in memory against Csos.CoreLib's
  sources; the LLVM tests check csosc's output with LLVM's `opt` and run it with `lli`

## Pipeline

    src/**/*.cs --Roslyn--> *.dll (IL) --csosc--> LLVM IR --clang--> kernel.o --ld.lld--> kernel.elf --Limine--> boots

csosc handles integers, floats, pointers, structs (with `[StructLayout]` and `[FieldOffset]`),
static fields and static constructors, objects, virtual and interface calls, casts, boxing,
arrays, string literals, generics, `try`/`finally`, locals, branches and switches so far.
Exceptions are next; csosc reports what it doesn't support yet. Where .NET would throw (division
by zero, an invalid cast, an index out of range, `throw` itself), compiled code traps for now, so
`catch` blocks never run; `finally` blocks run on the way out of their `try` blocks.

Generic code gets compiled once per instantiation it's used with: `List<int>` and `List<Thread>`
each get their own methods, layout, statics and `TypeInfo`, so calls through a `T` are direct
calls (no boxing for structs). Not yet: generic virtual methods, static virtual interface
members, variance (`IEnumerable<string>` isn't an `IEnumerable<object>`), and arrays as
`IEnumerable<T>` (C# allows the conversion, but calls through it trap).

Every object starts with a pointer to its type's `TypeInfo` (`src/Csos.Runtime/TypeInfo.cs`):
base type, size, interface map and vtable. Allocation, type checks and interface dispatch are C#
in `Csos.Runtime.Objects` and `Csos.Runtime.Arrays`, which csosc calls by name.

Native code (boot code, interrupt stubs, C) enters the program through `[UnmanagedCallersOnly]`
methods. Each is exported under its `EntryPoint`, or, without one, under `Namespace.Type.Method`
(nested types joined by dots too). Two methods exported under the same name are an error.

## Building

Needs the .NET 10 SDK, LLVM (clang, ld.lld, and `opt` and `lli` for the tests), and xorriso and
QEMU to boot. The first `make iso` downloads Limine's binary release into `build/limine`.

    make        # build csosc and the IL under build/bin/
    make kernel # compile and link the kernel: build/kernel.ll, build/kernel.elf
    make run    # boot it in QEMU (the serial port on stdio)
    make boot-test  # boot it without a display, and check it gets to "csos: boot ok"
    make dump   # print the kernel's, runtime's and core library's IL
    make roots  # list the [UnmanagedCallersOnly] methods and the symbols they're exported as
    make reachable  # list every method csosc would compile, and what reached it
    make test   # run csosc's tests
