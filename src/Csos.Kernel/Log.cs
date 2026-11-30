using System.Runtime.InteropServices;

namespace Csos.Kernel;

/// <summary>
/// The kernel's log: what it says goes to the console, a character at a time, once there's one
/// (a serial port, so far). Until then, what's written waits in a buffer (the first 16 KiB of
/// it), and comes out then. It allocates nothing: it works before the heap does.
/// </summary>
internal static unsafe class Log
{
    /// <summary>What's written before there's a console: no allocating, it's before the heap.</summary>
    [StructLayout(LayoutKind.Sequential, Size = EarlySize)]
    private struct EarlyBuffer { private byte _first; }

    private const int EarlySize = 16 * 1024;
    private static EarlyBuffer s_early;
    private static int s_earlyLength;
    private static delegate*<char, void> s_console;

    /// <summary>Has the log written out by the console's function, starting with what's been written so far.</summary>
    public static void SetConsole(delegate*<char, void> console)
    {
        s_console = console;
        fixed (EarlyBuffer* early = &s_early)
        {
            for (int i = 0; i < s_earlyLength; i++)
                console((char)((byte*)early)[i]);
        }
        s_earlyLength = 0;
    }

    public static void Write(char c)
    {
        var console = s_console;
        if (console != null)
        {
            console(c);
            return;
        }
        if (s_earlyLength < EarlySize)
        {
            fixed (EarlyBuffer* early = &s_early)
                ((byte*)early)[s_earlyLength++] = (byte)c;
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
