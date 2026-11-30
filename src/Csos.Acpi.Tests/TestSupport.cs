using System.Diagnostics;

namespace Csos.Acpi.Tests;

/// <summary>Compiles ASL to AML with ACPICA's iasl.</summary>
internal static class Asl
{
    private static readonly string s_directory = Path.Combine(Path.GetTempPath(), "csos-acpi-tests-" + Environment.ProcessId);

    /// <summary>A definition block (a DSDT, unless another signature is given) with the ASL as its body, compiled.</summary>
    public static byte[] Compile(string body, int revision = 2, string signature = "DSDT")
    {
        Directory.CreateDirectory(s_directory);
        string name = Guid.NewGuid().ToString("n");
        string source = Path.Combine(s_directory, name + ".asl");
        File.WriteAllText(source, $"DefinitionBlock (\"\", \"{signature}\", {revision}, \"CSOS\", \"TEST\", 1)\n{{\n{body}\n}}\n");
        var start = new ProcessStartInfo("iasl", ["-vs", "-vi", "-p", Path.Combine(s_directory, name), source])
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        using var process = Process.Start(start)!;
        string output = process.StandardOutput.ReadToEnd() + process.StandardError.ReadToEnd();
        if (!process.WaitForExit(30_000))
        {
            process.Kill();
            Assert.Fail("iasl didn't finish");
        }
        string aml = Path.Combine(s_directory, name + ".aml");
        Assert.True(process.ExitCode == 0 && File.Exists(aml), $"iasl failed:\n{output}");
        return File.ReadAllBytes(aml);
    }
}

/// <summary>
/// A machine for the interpreter: memory, I/O ports and PCI configuration space as sparse
/// bytes (reading what was never written gives the defaults), and a record of what happened.
/// </summary>
internal sealed class FakeHost : IAcpiHost
{
    public readonly Dictionary<ulong, byte> Memory = new();
    public readonly Dictionary<ushort, byte> Io = new();
    public readonly Dictionary<(PciLocation, ushort), byte> PciConfig = new();
    public readonly List<string> Accesses = new();
    public readonly List<string> Logs = new();
    public readonly List<(string Path, ulong Value)> Notifications = new();
    public byte DefaultByte = 0;
    public ulong Time;

    public ulong ReadMemory(ulong address, int width)
    {
        Accesses.Add($"read mem 0x{address:x} {width}");
        return ReadBytes(i => Memory.GetValueOrDefault(address + (ulong)i, DefaultByte), width);
    }

    public void WriteMemory(ulong address, int width, ulong value)
    {
        Accesses.Add($"write mem 0x{address:x} {width} 0x{value:x}");
        for (int i = 0; i < width; i++)
            Memory[address + (ulong)i] = (byte)(value >> (8 * i));
    }

    public ulong ReadIo(ushort port, int width)
    {
        Accesses.Add($"read io 0x{port:x} {width}");
        return ReadBytes(i => Io.GetValueOrDefault((ushort)(port + i), DefaultByte), width);
    }

    public void WriteIo(ushort port, int width, ulong value)
    {
        Accesses.Add($"write io 0x{port:x} {width} 0x{value:x}");
        for (int i = 0; i < width; i++)
            Io[(ushort)(port + i)] = (byte)(value >> (8 * i));
    }

    public ulong ReadPciConfig(PciLocation function, ushort offset, int width)
    {
        Accesses.Add($"read pci {function} 0x{offset:x} {width}");
        return ReadBytes(i => PciConfig.GetValueOrDefault((function, (ushort)(offset + i)), DefaultByte), width);
    }

    public void WritePciConfig(PciLocation function, ushort offset, int width, ulong value)
    {
        Accesses.Add($"write pci {function} 0x{offset:x} {width} 0x{value:x}");
        for (int i = 0; i < width; i++)
            PciConfig[(function, (ushort)(offset + i))] = (byte)(value >> (8 * i));
    }

    public void Stall(uint microseconds) => Time += microseconds * 10UL;
    public void Sleep(uint milliseconds) => Time += milliseconds * 10_000UL;
    public ulong Timer => Time;
    public void Log(string message) => Logs.Add(message);
    public void Notify(AcpiNode node, ulong value) => Notifications.Add((node.Path, value));

    private static ulong ReadBytes(Func<int, byte> read, int width)
    {
        ulong value = 0;
        for (int i = 0; i < width; i++)
            value |= (ulong)read(i) << (8 * i);
        return value;
    }
}

/// <summary>Loads tables into an interpreter on a fake host, and evaluates things.</summary>
internal sealed class Machine
{
    public readonly FakeHost Host = new();
    public readonly AmlInterpreter Aml;

    public Machine(string asl, int revision = 2)
    {
        Aml = new AmlInterpreter(Host);
        Aml.Load(Asl.Compile(asl, revision));
    }

    /// <summary>
    /// Loads the ASL with a method for each expression (E000, E001, ...), runs the method
    /// "TEST" if there is one, then evaluates each expression's method in turn.
    /// </summary>
    public static AmlObject[] Expressions(string asl, params string[] expressions)
    {
        var body = new System.Text.StringBuilder(asl);
        for (int i = 0; i < expressions.Length; i++)
            body.Append($"\nMethod (E{i:d3}, 0, Serialized) {{ Return ({expressions[i]}) }}");
        var machine = new Machine(body.ToString());
        if (machine.Aml.Namespace.Find("TEST") != null)
            machine.Evaluate("TEST");
        return expressions.Select((_, i) => machine.Evaluate($"E{i:d3}")).ToArray();
    }

    public static ulong[] IntegerExpressions(string asl, params string[] expressions) =>
        Expressions(asl, expressions).Select(e => Assert.IsType<AmlInteger>(e).Value).ToArray();

    public AmlObject Evaluate(string path, params AmlObject[] args)
    {
        var node = Aml.Namespace.Find(path);
        Assert.True(node != null, $"{path} doesn't exist");
        return Aml.Evaluate(node, args);
    }

    public ulong Integer(string path, params AmlObject[] args) => Assert.IsType<AmlInteger>(Evaluate(path, args)).Value;

    public string String(string path, params AmlObject[] args) => Assert.IsType<AmlString>(Evaluate(path, args)).Value;

    public byte[] Buffer(string path, params AmlObject[] args) => Assert.IsType<AmlBuffer>(Evaluate(path, args)).Data;
}
