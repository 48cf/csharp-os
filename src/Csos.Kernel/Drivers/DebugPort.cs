using Csos.Hardware;
using Csos.Hardware.X64;

namespace Csos.Kernel.Drivers;

/// <summary>
/// QEMU's and Bochs's debug port, I/O port 0xE9 on x86-64: each byte written to it comes out
/// (with QEMU's -debugcon). The log's early console, until there's a real one: it needs no
/// setting up, nor a heap.
/// </summary>
internal static unsafe class DebugPort
{
    private const ushort PortNumber = 0xE9;

    /// <summary>On x86-64, if the port is there (reading it gives 0xE9), has the log's early output go to it.</summary>
    public static void Start()
    {
        if (Arch.IsX86_64 && Port.In8(PortNumber) == 0xE9)
            Log.SetEarlyConsole(&Transmit);
    }

    private static void Transmit(char c)
    {
        if (Arch.IsX86_64)
            Port.Out8(PortNumber, (byte)c);
    }
}
