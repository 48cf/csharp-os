using System.Diagnostics;

namespace Csos.Fdt.Tests;

/// <summary>Compiles device tree source to a blob with dtc.</summary>
internal static class Dts
{
    /// <summary>The source, with the /dts-v1/; header, compiled and read.</summary>
    public static FlattenedDeviceTree Parse(string source) => FlattenedDeviceTree.Parse(Compile(source));

    public static byte[] Compile(string source)
    {
        var start = new ProcessStartInfo("dtc", ["-q", "-I", "dts", "-O", "dtb", "-o", "-", "-"])
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        using var process = Process.Start(start)!;
        process.StandardInput.Write("/dts-v1/;\n" + source);
        process.StandardInput.Close();
        using var blob = new MemoryStream();
        var copy = process.StandardOutput.BaseStream.CopyToAsync(blob);
        string errors = process.StandardError.ReadToEnd();
        if (!process.WaitForExit(30_000))
        {
            process.Kill();
            Assert.Fail("dtc didn't finish");
        }
        copy.Wait();
        Assert.True(process.ExitCode == 0, $"dtc failed:\n{errors}");
        return blob.ToArray();
    }
}

/// <summary>The device trees QEMU's machines have (from make fdt-dump).</summary>
internal static class Trees
{
    public static FlattenedDeviceTree Load(string name) => FlattenedDeviceTree.Parse(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Trees", name + ".dtb")));
}
