using System.Threading;
using Csos.Hardware;
using Csos.Hardware.X64;

namespace Csos.Kernel.Drivers;

/// <summary>
/// The serial port the kernel logs to: on x86-64, the first one (COM1, a 16550 UART at its I/O
/// ports); elsewhere, the console the firmware names (a PL011's registers, from the device tree's
/// /chosen), from once the kernel has found it (<see cref="UsePl011"/>). Until then, what's
/// written waits in a buffer (the first 16 KiB of it), and comes out then. QEMU shows it with
/// -serial stdio.
/// </summary>
internal static unsafe class Serial
{
    private const ushort Com1 = 0x3F8;
    private const ushort Data = Com1;
    private const ushort InterruptEnable = Com1 + 1;
    private const ushort FifoControl = Com1 + 2;
    private const ushort LineControl = Com1 + 3;
    private const ushort ModemControl = Com1 + 4;
    private const ushort LineStatus = Com1 + 5;
    private const byte TransmitterEmpty = 0x20;

    // A PL011's registers (32 bits wide): the data register, and the flag register, whose TXFF
    // says the transmit FIFO is full.
    private const int Pl011Data = 0x00, Pl011Flags = 0x18;
    private const uint Pl011TransmitFull = 1 << 5;

    private static uint* s_pl011;

    /// <summary>What's written before there's a console: no allocating, it's before the heap.</summary>
    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential, Size = EarlySize)]
    private struct EarlyBuffer { private byte _first; }

    private const int EarlySize = 16 * 1024;
    private static EarlyBuffer s_early;
    private static int s_earlyLength;

    /// <summary>On x86-64, sets COM1 up: 115200 baud, 8 data bits, no parity, 1 stop bit; no interrupts.</summary>
    public static void Initialize()
    {
        if (!Arch.IsX86_64)
            return;
        Port.Out8(InterruptEnable, 0x00);
        Port.Out8(LineControl, 0x80);   // the next two writes set the baud rate divisor
        Port.Out8(Data, 0x01);          // 115200 / 1
        Port.Out8(InterruptEnable, 0x00);
        Port.Out8(LineControl, 0x03);   // 8N1
        Port.Out8(FifoControl, 0xC7);   // enable and clear the FIFOs
        Port.Out8(ModemControl, 0x03);  // DTR and RTS
    }

    /// <summary>Logs to the PL011 whose registers (mapped uncached) are here, as the firmware set it up, starting with what's been written so far.</summary>
    public static void UsePl011(void* registers)
    {
        s_pl011 = (uint*)registers;
        fixed (EarlyBuffer* early = &s_early)
        {
            for (int i = 0; i < s_earlyLength; i++)
                Transmit((char)((byte*)early)[i]);
        }
        s_earlyLength = 0;
    }

    public static void Write(char c)
    {
        if (!Arch.IsX86_64 && s_pl011 == null)
        {
            if (s_earlyLength < EarlySize)
            {
                fixed (EarlyBuffer* early = &s_early)
                    ((byte*)early)[s_earlyLength++] = (byte)c;
            }
            return;
        }
        Transmit(c);
    }

    private static void Transmit(char c)
    {
        if (c == '\n')
            Transmit('\r');
        if (Arch.IsX86_64)
        {
            while ((Port.In8(LineStatus) & TransmitterEmpty) == 0)
                Cpu.Pause();
            Port.Out8(Data, (byte)c);
        }
        else
        {
            while ((Volatile.Read(ref s_pl011[Pl011Flags / 4]) & Pl011TransmitFull) != 0)
                Cpu.Pause();
            Volatile.Write(ref s_pl011[Pl011Data / 4], c);
        }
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
