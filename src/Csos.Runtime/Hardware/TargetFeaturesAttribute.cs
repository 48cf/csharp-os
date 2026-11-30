using System;

namespace Csos.Hardware;

/// <summary>
/// Compiles a method with the LLVM target features given, on the architecture: "-sse,-sse2"
/// keeps the compiler from using SSE registers in it, for code that runs before SSE is on.
/// </summary>
/// <remarks>
/// The features replace the ones clang compiles everything else with (its -march), rather than
/// being added to them: on RISC-V, "-f,-d" would take the M, A and C extensions away too, and
/// the D extension from under the lp64d ABI. A method can have one for each architecture, and
/// has its usual features on the others. LLVM doesn't inline a method into one with fewer
/// features, so what a method like this calls stays a call.
/// </remarks>
[AttributeUsage(AttributeTargets.Method, Inherited = false, AllowMultiple = true)]
public sealed class TargetFeaturesAttribute(Architecture architecture, string features) : Attribute
{
    public Architecture Architecture { get; } = architecture;
    public string Features { get; } = features;
}
