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
  - `Csos.Runtime`: what compiled code calls into: allocation, and later the GC, casts and exceptions
  - `Csos.Kernel`: the kernel
- `csosc.Tests/`: csosc's tests. Test programs are C# compiled in memory against Csos.CoreLib's
  sources; the LLVM tests check csosc's output with LLVM's `opt` and run it with `lli`

## Pipeline

    src/**/*.cs --Roslyn--> *.dll (IL) --csosc--> LLVM IR --clang/ld.lld--> kernel

csosc handles integers, floats, pointers, structs (with `[StructLayout]` and `[FieldOffset]`),
static fields and static constructors, objects and virtual calls, casts, boxing, string literals,
locals, branches and switches so far. Interfaces, arrays, generics and exceptions are next; csosc
reports them as not supported yet. Where .NET would throw (division by zero, an invalid cast),
compiled code traps for now.

Every object starts with a pointer to its type's `TypeInfo` (`src/Csos.Runtime/TypeInfo.cs`):
base type, size and vtable. Allocation and type checks are C# in `Csos.Runtime.Objects`, which
csosc calls by name.

Native code (boot code, interrupt stubs, C) enters the program through `[UnmanagedCallersOnly]`
methods. Each is exported under its `EntryPoint`, or, without one, under `Namespace.Type.Method`
(nested types joined by dots too). Two methods exported under the same name are an error.

## Building

Needs the .NET 10 SDK, and LLVM (clang, and `opt` and `lli` for the tests).

    make        # build csosc and the IL under build/bin/
    make kernel # compile the kernel to build/kernel.ll and build/kernel.o (TARGET=aarch64-unknown-none-elf, ...)
    make dump   # print the kernel's, runtime's and core library's IL
    make roots  # list the [UnmanagedCallersOnly] methods and the symbols they're exported as
    make reachable  # list every method csosc would compile, and what reached it
    make test   # run csosc's tests
