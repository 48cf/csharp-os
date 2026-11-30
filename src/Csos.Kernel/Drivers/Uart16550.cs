using System.Threading;
using Csos.Hardware;
using Csos.Hardware.X64;

namespace Csos.Kernel.Drivers;

/// <summary>
/// A 16550 UART as the log's console: on x86-64, COM1, at its I/O ports; elsewhere, one whose
/// registers are memory-mapped (where the firmware says). It only transmits, polling.
/// </summary>
internal static unsafe class Uart16550
{
    private const ushort Com1 = 0x3F8;
    private const int Data = 0, InterruptEnable = 1, FifoControl = 2, LineControl = 3, ModemControl = 4, LineStatus = 5;
    private const byte TransmitterEmpty = 0x20;

    // Memory-mapped: its registers, each 1 << s_shift bytes after the last, s_width wide. Null for COM1.
    private static byte* s_registers;
    private static int s_shift, s_width;

    /// <summary>On x86-64, sets COM1 up (115200 baud, 8 data bits, no parity, 1 stop bit; no interrupts), and logs to it.</summary>
    public static void StartCom1()
    {
        if (!Arch.IsX86_64)
            return;
        Port.Out8(Com1 + InterruptEnable, 0x00);
        Port.Out8(Com1 + LineControl, 0x80);   // the next two writes set the baud rate divisor
        Port.Out8(Com1 + Data, 0x01);          // 115200 / 1
        Port.Out8(Com1 + InterruptEnable, 0x00);
        Port.Out8(Com1 + LineControl, 0x03);   // 8N1
        Port.Out8(Com1 + FifoControl, 0xC7);   // enable and clear the FIFOs
        Port.Out8(Com1 + ModemControl, 0x03);  // DTR and RTS
        Log.SetConsole(&TransmitCom1);
    }

    /// <summary>
    /// Logs to the memory-mapped 16550 whose registers (mapped uncached) are here, 1 &lt;&lt;
    /// shift bytes apart and width bytes wide (the device tree's reg-shift and reg-io-width), as
    /// the firmware set it up.
    /// </summary>
    public static void StartMemoryMapped(void* registers, int shift, int width)
    {
        s_shift = shift;
        s_width = width;
        s_registers = (byte*)registers;
        Log.SetConsole(&TransmitMemoryMapped);
    }

    private static void TransmitCom1(char c)
    {
        if (!Arch.IsX86_64)
            return;
        if (c == '\n')
            TransmitCom1('\r');
        while ((Port.In8(Com1 + LineStatus) & TransmitterEmpty) == 0)
            Cpu.Pause();
        Port.Out8(Com1 + Data, (byte)c);
    }

    private static void TransmitMemoryMapped(char c)
    {
        if (c == '\n')
            TransmitMemoryMapped('\r');
        while ((Read(LineStatus) & TransmitterEmpty) == 0)
            Cpu.Pause();
        Write(Data, (byte)c);
    }

    private static byte Read(int register)
    {
        byte* address = s_registers + (register << s_shift);
        return s_width == 4 ? (byte)Volatile.Read(ref *(uint*)address) : Volatile.Read(ref *address);
    }

    private static void Write(int register, byte value)
    {
        byte* address = s_registers + (register << s_shift);
        if (s_width == 4)
            Volatile.Write(ref *(uint*)address, value);
        else
            Volatile.Write(ref *address, value);
    }
}
