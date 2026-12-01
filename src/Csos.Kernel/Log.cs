using System.Runtime.InteropServices;
using Csos.Kernel.Threading;

namespace Csos.Kernel;

/// <summary>
/// The kernel's log: what it says goes to the console, a character at a time, once there's one
/// (a serial port, so far). Until then, what's written waits in a buffer (the first 64 KiB of
/// it), and comes out then; it also goes straight out to the early console, if there's one (a
/// debug port, which can't be counted on to be read by anything). It allocates nothing: it works
/// before the heap does.
/// </summary>
internal static unsafe class Log
{
    /// <summary>What's written before there's a console: no allocating, it's before the heap.</summary>
    [StructLayout(LayoutKind.Sequential, Size = EarlySize)]
    private struct EarlyBuffer { private byte _first; }

    private const int EarlySize = 64 * 1024;
    private static EarlyBuffer s_early;
    private static int s_earlyLength;
    private static delegate*<char, void> s_console, s_earlyConsole;
    private static delegate*<void> s_flush;

    /// <summary>Whether there's a console yet (not just an early one).</summary>
    public static bool HasConsole => s_console != null;

    /// <summary>Has what's written until there's a console go out by the function too (as well as waiting for the console).</summary>
    public static void SetEarlyConsole(delegate*<char, void> console)
    {
        s_earlyConsole = console;
        fixed (EarlyBuffer* early = &s_early)
        {
            for (int i = 0; i < s_earlyLength; i++)
                console((char)((byte*)early)[i]);
        }
    }

    /// <summary>
    /// Has the log written out by the console's function, starting with what's been written so
    /// far (and not by the early console any more). If the console holds on to what's written
    /// (to send it later), flush sends it all now.
    /// </summary>
    public static void SetConsole(delegate*<char, void> console, delegate*<void> flush = null)
    {
        s_console = console;
        s_flush = flush;
        s_earlyConsole = null;
        fixed (EarlyBuffer* early = &s_early)
        {
            for (int i = 0; i < s_earlyLength; i++)
                console((char)((byte*)early)[i]);
        }
        s_earlyLength = 0;
    }

    /// <summary>Has the console send what it's holding on to, before the kernel halts.</summary>
    public static void Flush()
    {
        var flush = s_flush;
        if (flush != null)
            flush();
    }

    public static void Write(char c)
    {
        var console = s_console;
        if (console != null)
        {
            console(c);
            return;
        }
        var earlyConsole = s_earlyConsole;
        if (earlyConsole != null)
            earlyConsole(c);
        if (s_earlyLength < EarlySize)
        {
            fixed (EarlyBuffer* early = &s_early)
                ((byte*)early)[s_earlyLength++] = (byte)c;
        }
    }

    // Keeps what's written in one go together, once there's a heap to create it on.
    private static SpinLock s_lock;

    /// <summary>Has writing a string take a lock from now on: the heap calls this once it's up, before there are threads.</summary>
    public static void EnableLocking() => s_lock = new SpinLock("log");

    /// <summary>
    /// The lock, with interrupts disabled (handlers log too); none if there's none yet, or this
    /// processor holds it already: a fault in the middle of writing, whose panic writes too.
    /// </summary>
    private static SpinLock.Scope Lock() =>
        s_lock == null || s_lock.IsHeldByThisProcessor ? default : s_lock.LockDisablingInterrupts();

    /// <summary>Writes the text in one go: no other thread's (or handler's) writing comes out in the middle of it.</summary>
    public static void Write(string text)
    {
        using var _ = Lock();
        for (int i = 0; i < text.Length; i++)
            Write(text[i]);
    }

    /// <summary>Writes the text and a line break in one go.</summary>
    public static void WriteLine(string text)
    {
        // Not through Write(text), which would take the lock again: until the boot processor has
        // its Processor, the lock can't tell this processor holds it already.
        using var _ = Lock();
        for (int i = 0; i < text.Length; i++)
            Write(text[i]);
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
