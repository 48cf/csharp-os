using System.Diagnostics;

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
    /// Builds the IR (for the host, with Csos.Unwinder) into a static Linux executable without
    /// a C library, the way the kernel is built: clang -O2, then ld.lld with a linker script that
    /// keeps the unwind tables. Runs it and returns its exit code (128 + the signal, if one kills it).
    /// </summary>
    public static int RunNative(string ir)
    {
        string directory = TestAssemblies.NewDirectory();
        string Path(string name) => System.IO.Path.Combine(directory, name);
        File.WriteAllText(Path("program.ll"), ir);
        File.WriteAllText(Path("start.S"), NativeStart);
        File.WriteAllText(Path("link.ld"), NativeLinkerScript);
        RunTool("clang", ["--target=x86_64-pc-linux-gnu", "-O2", "-c", Path("program.ll"), "-o", Path("program.o")]);
        RunTool("clang", ["--target=x86_64-pc-linux-gnu", "-c", Path("start.S"), "-o", Path("start.o")]);
        RunTool("ld.lld", ["-static", "-nostdlib", "--eh-frame-hdr", "-T", Path("link.ld"), Path("start.o"), Path("program.o"), "-o", Path("program")]);
        var (exitCode, _, _) = Run(Path("program"), [], null);
        return exitCode;
    }

    /// <summary>
    /// _start calls main and exits with what it returns; its CFI says the stack ends there. exit
    /// is for tests that call it (there's no C library).
    /// </summary>
    private const string NativeStart = """
            .text
            .globl _start
            .type _start, @function
        _start:
            .cfi_startproc
            .cfi_undefined rip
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
