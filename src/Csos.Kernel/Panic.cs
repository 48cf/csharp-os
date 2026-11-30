using Csos.Hardware;

namespace Csos.Kernel;

/// <summary>Stopping the kernel when it can't go on.</summary>
internal static class Panic
{
    /// <summary>Logs the message and halts. Allocates nothing, so it works before the heap does.</summary>
    public static void Halt(string message)
    {
        Log.Write("csos: panic: ");
        Log.WriteLine(message);
        Stop();
    }

    /// <summary>Halts the CPU for good, once the console's sent what's been logged.</summary>
    public static void Stop()
    {
        Log.Flush();
        while (true)
        {
            Cpu.DisableInterrupts();
            Cpu.Halt();
        }
    }
}
