using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Csos.Hardware.X64;
using Csos.Kernel.Interrupts;
using Csos.Kernel.Tasks;

namespace Csos.Kernel.Drivers;

/// <summary>
/// The PS/2 keyboard, on IRQ 1: its interrupt handler turns scan codes (set 1, which the
/// controller translates to) into characters, US layout, and queues them for TryRead and
/// ReadAsync.
/// </summary>
internal static unsafe class Keyboard
{
    private const ushort DataPort = 0x60;
    private const ushort StatusPort = 0x64;
    private const int Irq = 1;

    // The characters the handler queued and TryRead hasn't taken: a ring buffer, which the
    // handler only writes at _tail and TryRead only reads at _head.
    private static char[] s_buffer;
    private static int s_head, s_tail;
    private static bool s_shift, s_capsLock, s_extended;

    private static string s_normal, s_shifted;
    private static IrqSubscription s_subscription;

    // ReadAsync's callers still waiting, first come first served (only the event loop touches
    // it); and the signal the handler raises when it queues a character.
    private static List<TaskCompletionSource<char>> s_readers;
    private static InterruptSignal s_typed;

    public static void Initialize()
    {
        s_buffer = new char[256];
        s_readers = new List<TaskCompletionSource<char>>();
        s_typed = new InterruptSignal(CompleteReads);
        // Scan codes 0x00 to 0x39 (escape to space), unshifted and shifted; '\0' for keys with no character.
        s_normal = "\0\x1b" + "1234567890-=\b\tqwertyuiop[]\n\0asdfghjkl;'`\0\\zxcvbnm,./\0*\0 ";
        s_shifted = "\0\x1b" + "!@#$%^&*()_+\b\tQWERTYUIOP{}\n\0ASDFGHJKL:\"~\0|ZXCVBNM<>?\0*\0 ";
        // Drop anything the controller has buffered.
        while ((Port.In8(StatusPort) & 1) != 0)
            Port.In8(DataPort);
        var (pin, configuration) = GlobalIrqs.Isa(Irq);
        pin.Configure(configuration);
        s_subscription = pin.Subscribe("ps2-keyboard", OnInterrupt);
    }

    /// <summary>The next character typed, if there is one.</summary>
    public static bool TryRead(out char c)
    {
        int head = System.Threading.Volatile.Read(ref s_head);
        if (head == System.Threading.Volatile.Read(ref s_tail))
        {
            c = '\0';
            return false;
        }
        c = s_buffer[head];
        System.Threading.Volatile.Write(ref s_head, (head + 1) % s_buffer.Length);
        return true;
    }

    /// <summary>The next character typed: now if there's one, or when there is. Needs the event loop.</summary>
    public static Task<char> ReadAsync(CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested)
            return Task.FromCanceled<char>(cancellationToken);
        if (s_readers.Count == 0 && TryRead(out char c))
            return Task.FromResult(c);
        var reader = new TaskCompletionSource<char>();
        s_readers.Add(reader);
        if (cancellationToken.CanBeCanceled)
        {
            var registration = cancellationToken.Register(() =>
            {
                s_readers.Remove(reader);
                reader.TrySetCanceled(cancellationToken);
            });
            reader.Task.GetAwaiter().UnsafeOnCompleted(registration.Dispose);
        }
        return reader.Task;
    }

    /// <summary>On the event loop: hands what's been typed to the readers waiting.</summary>
    private static void CompleteReads()
    {
        while (s_readers.Count > 0 && TryRead(out char c))
        {
            var reader = s_readers[0];
            s_readers.RemoveAt(0);
            reader.TrySetResult(c);
        }
    }

    private static IrqResult OnInterrupt()
    {
        // The controller says whether it has a byte; on a shared line, this may not be its interrupt.
        if ((Port.In8(StatusPort) & 1) == 0)
            return IrqResult.NotMine;
        byte code = Port.In8(DataPort);
        HandleScanCode(code);
        return IrqResult.Handled;
    }

    private static void HandleScanCode(byte code)
    {
        if (code == 0xE0)
        {
            s_extended = true; // the next code is an extended key's (arrows, right control, ...)
            return;
        }
        bool extended = s_extended;
        s_extended = false;
        bool released = (code & 0x80) != 0;
        int key = code & 0x7F;
        if (key == 0x2A || key == 0x36) // left and right shift
        {
            s_shift = !released;
            return;
        }
        if (released || extended)
            return;
        if (key == 0x3A)
        {
            s_capsLock = !s_capsLock;
            return;
        }
        if (key >= s_normal.Length)
            return;

        char c = s_shift ? s_shifted[key] : s_normal[key];
        if (s_capsLock && char.IsLetter(c))
            c = s_shift ? char.ToLower(c) : char.ToUpper(c);
        if (c == '\0')
            return;
        int tail = s_tail;
        int next = (tail + 1) % s_buffer.Length;
        if (next == s_head)
            return; // full: the character is lost
        s_buffer[tail] = c;
        System.Threading.Volatile.Write(ref s_tail, next);
        s_typed.Raise();
    }
}
