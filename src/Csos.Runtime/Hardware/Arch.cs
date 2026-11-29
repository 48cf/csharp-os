using System.Runtime.CompilerServices;

namespace Csos.Hardware;

/// <summary>
/// The architecture being compiled for. These are constants to csosc: in
/// <c>if (Arch.IsX86_64) { ... }</c> the branch not taken isn't compiled at all, so it may use
/// another architecture's intrinsics.
/// </summary>
public static class Arch
{
    public static extern bool IsX86_64 { [Intrinsic] get; }
    public static extern bool IsAArch64 { [Intrinsic] get; }
    public static extern bool IsRiscV64 { [Intrinsic] get; }
}
