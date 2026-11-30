using Csos.Hardware.X64;
using Csos.Kernel.Drivers;

namespace Csos.Kernel;

/// <summary>Stopping the kernel when it can't go on.</summary>
internal static class Panic
{
    /// <summary>Logs the message and halts. Allocates nothing, so it works before the heap does.</summary>
    public static void Halt(string message)
    {
        Serial.Write("csos: panic: ");
        Serial.WriteLine(message);
        Stop();
    }

    /// <summary>Halts the CPU for good.</summary>
    public static void Stop()
    {
        while (true)
        {
            Cpu.DisableInterrupts();
            Cpu.Halt();
        }
    }
}
