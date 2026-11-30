using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Csosc.Tests;

/// <summary>Runs LLVM's command-line tools on IR text.</summary>
internal static class LLVMTools
{
    private static readonly TimeSpan s_timeout = TimeSpan.FromSeconds(30);

    /// <summary>Checks the IR with LLVM's verifier; fails the test with opt's message if it's invalid.</summary>
    public static void Verify(string ir)
    {
        var (exitCode, _, stderr) = Run("opt", ["-passes=verify", "-disable-output"], ir);
        Assert.True(exitCode == 0, $"opt rejected the IR:\n{stderr}\n{ir}");
    }

    /// <summary>Runs the IR's main with lli and returns its exit code.</summary>
    public static int Interpret(string ir)
    {
        var (exitCode, _, stderr) = Run("lli", [], ir);
        Assert.True(stderr.Length == 0, $"lli: {stderr}\n{ir}");
        return exitCode;
    }

    /// <summary>Runs the IR's main with lli, which must die from a trap (SIGILL or SIGTRAP), as code does where .NET would throw.</summary>
    public static void InterpretExpectingTrap(string ir)
    {
        var (exitCode, _, stderr) = Run("lli", [], ir);
        // Killed by a signal: 128 + SIGILL (4) or SIGTRAP (5).
        Assert.True(exitCode is 132 or 133, $"lli exited with {exitCode} instead of trapping:\n{stderr}\n{ir}");
    }

    /// <summary>
    /// Builds the IR (with Csos.Unwinder, for x86_64-pc-linux-gnu, aarch64-unknown-linux-gnu or riscv64-unknown-linux-gnu)
    /// into a static Linux executable without a C library, the way the kernel is built: clang
    /// -O2, then ld.lld with a linker script that keeps the unwind tables. Runs it, under QEMU's
    /// user mode if it's for another architecture than the host's, and returns its exit code
    /// (128 + the signal, if one kills it).
    /// </summary>
    public static int RunNative(string ir, string triple)
    {
        var architecture = ArchitectureOf(triple);
        string start = architecture switch
        {
            Architecture.X64 => X64Start,
            Architecture.Arm64 => AArch64Start,
            Architecture.RiscV64 => RiscV64Start,
            _ => throw new PlatformNotSupportedException($"no _start for {triple}"),
        };
        string directory = TestAssemblies.NewDirectory();
        string Path(string name) => System.IO.Path.Combine(directory, name);
        File.WriteAllText(Path("program.ll"), ir);
        File.WriteAllText(Path("start.S"), start);
        File.WriteAllText(Path("link.ld"), NativeLinkerScript);
        // On AArch64 Linux, clang would call libgcc's helpers for atomics (outline atomics),
        // which there's no libgcc to give; the kernel's target (aarch64-unknown-none-elf) doesn't.
        string[] atomics = architecture == Architecture.Arm64 ? ["-mno-outline-atomics"] : [];
        RunTool("clang", [$"--target={triple}", "-O2", .. atomics, "-c", Path("program.ll"), "-o", Path("program.o")]);
        RunTool("clang", [$"--target={triple}", "-c", Path("start.S"), "-o", Path("start.o")]);
        RunTool("ld.lld", ["-static", "-nostdlib", "--eh-frame-hdr", "-T", Path("link.ld"), Path("start.o"), Path("program.o"), "-o", Path("program")]);
        var (exitCode, _, _) = architecture == RuntimeInformation.OSArchitecture
            ? Run(Path("program"), [], null)
            : Run(QemuUser(triple), [Path("program")], null);
        return exitCode;
    }

    /// <summary>The architecture an LLVM triple is for, by its first component.</summary>
    private static Architecture ArchitectureOf(string triple) => triple.Split('-')[0] switch
    {
        "x86_64" => Architecture.X64,
        "aarch64" => Architecture.Arm64,
        "riscv64" => Architecture.RiscV64,
        var other => throw new PlatformNotSupportedException($"no architecture for {other}"),
    };

    /// <summary>
    /// QEMU's user mode for Linux programs of the triple's architecture: qemu-aarch64, say, or
    /// the static build some distributions name qemu-aarch64-static.
    /// </summary>
    private static string QemuUser(string triple)
    {
        string qemu = "qemu-" + triple.Split('-')[0];
        bool onPath = Environment.GetEnvironmentVariable("PATH")!.Split(':').Any(d => File.Exists(System.IO.Path.Combine(d, qemu)));
        return onPath ? qemu : qemu + "-static";
    }

    /// <summary>
    /// _start points GS's base at the block of processor statics, calls main and exits with what
    /// it returns; its CFI says the stack ends there. exit is for tests that call it (there's no C
    /// library).
    /// </summary>
    private const string X64Start = """
            .text
            .globl _start
            .type _start, @function
        _start:
            .cfi_startproc
            .cfi_undefined rip
            # GS's base: the block of processor statics (arch_prctl(ARCH_SET_GS, block)).
            lea csosc_processor_statics(%rip), %rsi
            mov $0x1001, %edi
            mov $158, %eax
            syscall
            xor %ebp, %ebp
            and $-16, %rsp
            call main
            mov %eax, %edi
            mov $231, %eax  # exit_group
            syscall
            .cfi_endproc

            .globl exit
            .type exit, @function
        exit:
            mov $231, %eax
            syscall
        """;

    /// <summary>The same for riscv64 (ra is DWARF register 1), with tp pointing at the processor statics, as GS's base does above.</summary>
    private const string RiscV64Start = """
            .text
            .globl _start
            .type _start, @function
        _start:
            .cfi_startproc
            .cfi_undefined ra
            la tp, csosc_processor_statics  # the block of processor statics
            li fp, 0
            li ra, 0
            call main
            li a7, 94       # exit_group
            ecall
            .cfi_endproc

            .globl exit
            .type exit, @function
        exit:
            li a7, 94
            ecall
        """;

    /// <summary>The same for aarch64, with x18 pointing at the processor statics: the kernel starts it with sp 16-byte aligned.</summary>
    private const string AArch64Start = """
            .text
            .globl _start
            .type _start, @function
        _start:
            .cfi_startproc
            .cfi_undefined x30
            adrp x18, csosc_processor_statics  // the block of processor statics
            add x18, x18, :lo12:csosc_processor_statics
            mov x29, xzr
            mov x30, xzr
            bl main
            mov x8, #94     // exit_group
            svc #0
            .cfi_endproc

            .globl exit
            .type exit, @function
        exit:
            mov x8, #94
            svc #0
        """;

    /// <summary>Each kind of section on its own pages; __eh_frame_hdr_start is where Csos.Unwinder finds the unwind tables.</summary>
    private const string NativeLinkerScript = """
        ENTRY(_start)
        SECTIONS
        {
            . = 0x400000 + SIZEOF_HEADERS;
            .text : { *(.text .text.*) }
            . = ALIGN(CONSTANT(MAXPAGESIZE));
            .rodata : { *(.rodata .rodata.*) *(.gcc_except_table .gcc_except_table.*) }
            .eh_frame_hdr : { __eh_frame_hdr_start = .; *(.eh_frame_hdr) }
            .eh_frame : { KEEP(*(.eh_frame)) }
            . = ALIGN(CONSTANT(MAXPAGESIZE));
            .data : { *(.data .data.*) }
            .bss : { *(.bss .bss.*) *(COMMON) }
        }
        """;

    private static void RunTool(string tool, string[] arguments)
    {
        var (exitCode, _, stderr) = Run(tool, arguments, null);
        Assert.True(exitCode == 0, $"{tool} {string.Join(" ", arguments)} failed:\n{stderr}");
    }

    /// <summary>Runs a program; with stdin, it's given that and the argument "-" (LLVM's tools read their input from it).</summary>
    private static (int ExitCode, string Stdout, string Stderr) Run(string tool, string[] arguments, string? stdin)
    {
        var info = new ProcessStartInfo(tool)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (string argument in arguments)
            info.ArgumentList.Add(argument);
        if (stdin != null)
            info.ArgumentList.Add("-");

        using var process = Process.Start(info) ?? throw new InvalidOperationException($"couldn't start {tool}");
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        if (stdin != null)
            process.StandardInput.Write(stdin);
        process.StandardInput.Close();
        if (!process.WaitForExit(s_timeout))
        {
            process.Kill();
            throw new TimeoutException($"{tool} didn't finish within {s_timeout.TotalSeconds}s");
        }
        return (process.ExitCode, stdout.Result, stderr.Result);
    }
}
