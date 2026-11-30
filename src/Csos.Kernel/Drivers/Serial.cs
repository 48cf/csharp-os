using Csos.Hardware;
using Csos.Hardware.X64;

namespace Csos.Kernel.Drivers;

/// <summary>The first serial port (COM1, a 16550 UART): the kernel's log. QEMU shows it with -serial stdio.</summary>
internal static class Serial
{
    private const ushort Com1 = 0x3F8;
    private const ushort Data = Com1;
    private const ushort InterruptEnable = Com1 + 1;
    private const ushort FifoControl = Com1 + 2;
    private const ushort LineControl = Com1 + 3;
    private const ushort ModemControl = Com1 + 4;
    private const ushort LineStatus = Com1 + 5;
    private const byte TransmitterEmpty = 0x20;

    /// <summary>115200 baud, 8 data bits, no parity, 1 stop bit; no interrupts.</summary>
    public static void Initialize()
    {
        Port.Out8(InterruptEnable, 0x00);
        Port.Out8(LineControl, 0x80);   // the next two writes set the baud rate divisor
        Port.Out8(Data, 0x01);          // 115200 / 1
        Port.Out8(InterruptEnable, 0x00);
        Port.Out8(LineControl, 0x03);   // 8N1
        Port.Out8(FifoControl, 0xC7);   // enable and clear the FIFOs
        Port.Out8(ModemControl, 0x03);  // DTR and RTS
    }

    public static void Write(char c)
    {
        if (c == '\n')
            Write('\r');
        while ((Port.In8(LineStatus) & TransmitterEmpty) == 0)
            Cpu.Pause();
        Port.Out8(Data, (byte)c);
    }

    public static void Write(string text)
    {
        for (int i = 0; i < text.Length; i++)
            Write(text[i]);
    }

    public static void WriteLine(string text)
    {
        Write(text);
        Write('\n');
    }

    public static void WriteDecimal(ulong value)
    {
        if (value >= 10)
            WriteDecimal(value / 10);
        Write((char)('0' + (int)(value % 10)));
    }

    public static void WriteHex(ulong value)
    {
        Write("0x");
        for (int shift = 60; shift >= 0; shift -= 4)
        {
            int digit = (int)((value >> shift) & 0xF);
            Write((char)(digit < 10 ? '0' + digit : 'a' + digit - 10));
        }
    }
}
