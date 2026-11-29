namespace Csosc.CodeGen;

internal enum Architecture { X86_64, AArch64, RiscV64 }

/// <summary>
/// The machine csosc compiles for: its LLVM target triple, and what follows from its
/// architecture (data layout, pointer size).
/// </summary>
internal sealed class Target
{
    private Target(string triple, Architecture architecture, string dataLayout)
    {
        Triple = triple;
        Architecture = architecture;
        DataLayout = dataLayout;
    }

    public string Triple { get; }
    public Architecture Architecture { get; }
    /// <summary>What clang uses for the architecture; LLVM rejects a module whose layout doesn't match its target.</summary>
    public string DataLayout { get; }
    /// <summary>No operating system underneath (the triple's OS is none): code for a kernel.</summary>
    public bool IsFreestanding => Triple.Split('-') is [_, _, "none", ..] or [_, "none", ..];

    /// <summary>The width of pointers and native ints (nint, nuint).</summary>
    public int PointerBits => 64;

    /// <summary>A target from an LLVM triple, such as x86_64-unknown-none-elf or aarch64-unknown-linux-gnu.</summary>
    public static Target FromTriple(string triple)
    {
        string arch = triple.Split('-')[0];
        return arch switch
        {
            "x86_64" => new Target(triple, Architecture.X86_64,
                "e-m:e-p270:32:32-p271:32:32-p272:64:64-i64:64-i128:128-f80:128-n8:16:32:64-S128"),
            "aarch64" => new Target(triple, Architecture.AArch64,
                "e-m:e-p270:32:32-p271:32:32-p272:64:64-i8:8:32-i16:16:32-i64:64-i128:128-n32:64-S128-Fn32"),
            "riscv64" => new Target(triple, Architecture.RiscV64,
                "e-m:e-p:64:64-i64:64-i128:128-n32:64-S128"),
            _ => throw new CompilationException($"unsupported target {triple}: csosc compiles for x86_64, aarch64 and riscv64"),
        };
    }
}
