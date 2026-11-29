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

    private static (int ExitCode, string Stdout, string Stderr) Run(string tool, string[] arguments, string stdin)
    {
        var info = new ProcessStartInfo(tool)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (string argument in arguments)
            info.ArgumentList.Add(argument);
        info.ArgumentList.Add("-"); // read the IR from stdin

        using var process = Process.Start(info) ?? throw new InvalidOperationException($"couldn't start {tool}");
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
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
