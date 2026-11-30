using System;

namespace Csos.Hardware;

/// <summary>The architectures csos is compiled for.</summary>
public enum Architecture
{
    X86_64,
    AArch64,
    RiscV64,
}

/// <summary>
/// Makes an extern method a piece of inline assembly: csosc emits it wherever the method is
/// called, with the arguments as its inputs and the return value as its output.
/// </summary>
/// <remarks>
/// Assembly is LLVM's inline assembly (AT&amp;T syntax on x86-64, GNU syntax on AArch64): $0, $1, ... are the operands,
/// in the constraints' order, and $$ is a literal $. Constraints is LLVM's constraint string:
/// the output first, if the method returns something, then an input for each parameter in
/// order, then what it clobbers (~{memory}: the compiler mustn't move memory accesses across it).
/// A method can have one for each architecture, and calls to it become the one for the
/// architecture being compiled for. Calling it when compiling for one it has none for is an
/// error, unless the call is in a branch on Csos.Hardware.Arch that isn't taken there.
/// </remarks>
[AttributeUsage(AttributeTargets.Method, Inherited = false, AllowMultiple = true)]
public sealed class InlineAssemblyAttribute(Architecture architecture, string assembly, string constraints) : Attribute
{
    public Architecture Architecture { get; } = architecture;
    public string Assembly { get; } = assembly;
    public string Constraints { get; } = constraints;
}
