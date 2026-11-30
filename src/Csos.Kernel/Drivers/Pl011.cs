using System.Threading;
using Csos.Hardware;

namespace Csos.Kernel.Drivers;

/// <summary>An Arm PL011 UART as the log's console, as the firmware set it up. It only transmits, polling.</summary>
internal static unsafe class Pl011
{
    // Its registers (32 bits wide): the data register, and the flag register, whose TXFF says the
    // transmit FIFO is full.
    private const int DataRegister = 0x00, FlagRegister = 0x18;
    private const uint TransmitFull = 1 << 5;

    private static uint* s_registers;

    /// <summary>Logs to the PL011 whose registers (mapped uncached) are here.</summary>
    public static void Start(void* registers)
    {
        s_registers = (uint*)registers;
        Log.SetConsole(&Transmit);
    }

    private static void Transmit(char c)
    {
        if (c == '\n')
            Transmit('\r');
        while ((Volatile.Read(ref s_registers[FlagRegister / 4]) & TransmitFull) != 0)
            Cpu.Pause();
        Volatile.Write(ref s_registers[DataRegister / 4], c);
    }
}
