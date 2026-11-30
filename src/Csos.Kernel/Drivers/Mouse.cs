using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Csos.Hardware.X64;
using Csos.Kernel.Acpi;
using Csos.Kernel.Devices;
using Csos.Kernel.Interrupts;
using Csos.Kernel.Tasks;

namespace Csos.Kernel.Drivers;

[Flags]
internal enum MouseButtons : byte
{
    None = 0,
    Left = 1,
    Right = 2,
    Middle = 4,
}

/// <summary>What the mouse did: how far it moved (in its counts: right and down are positive, as on a screen), the wheel, and which buttons are down.</summary>
internal readonly struct MouseEvent(int deltaX, int deltaY, int wheel, MouseButtons buttons)
{
    public int DeltaX { get; } = deltaX;
    public int DeltaY { get; } = deltaY;
    /// <summary>Wheel clicks: positive is towards the user (scrolling down). Always 0 without a wheel.</summary>
    public int Wheel { get; } = wheel;
    public MouseButtons Buttons { get; } = buttons;
}

/// <summary>
/// The PS/2 mouse, on the controller's aux port: its interrupt handler puts each packet
/// together (3 bytes, or 4 with a wheel), and queues it as a MouseEvent for TryRead and
/// ReadAsync.
/// </summary>
internal static class Mouse
{
    // Mouse commands.
    private const byte SetDefaults = 0xF6, EnableReporting = 0xF4, SetSampleRate = 0xF3, GetId = 0xF2;

    // The events the handler queued and TryRead hasn't taken: a ring buffer, which the handler
    // only writes at s_tail and TryRead only reads at s_head.
    private static MouseEvent[] s_events;
    private static int s_head, s_tail;
    // The packet being put together.
    private static byte[] s_packet;
    private static int s_received, s_packetSize = 3;

    private static IrqSubscription s_subscription;
    private static List<TaskCompletionSource<MouseEvent>> s_readers;
    private static InterruptSignal s_moved;

    /// <summary>Whether a mouse has been started.</summary>
    public static bool Started => s_subscription != null;

    /// <summary>Whether it has a wheel (it said it was an IntelliMouse).</summary>
    public static bool HasWheel => s_packetSize == 4;

    /// <summary>Gets reading ready, the first time: when the mouse starts, or someone reads first (never in an interrupt: it allocates).</summary>
    private static void EnsureReady()
    {
        if (s_readers != null)
            return;
        s_events = new MouseEvent[64];
        s_packet = new byte[4];
        s_readers = new List<TaskCompletionSource<MouseEvent>>();
        s_moved = new InterruptSignal(CompleteReads);
    }

    /// <summary>
    /// Starts the mouse on the controller's aux port, interrupting on the pin: sets its defaults,
    /// asks for a wheel (an IntelliMouse says ID 3 after the sample rates 200, 100, 80), and has
    /// it report. Throws if it doesn't answer.
    /// </summary>
    public static void Start(IrqPin pin, IrqConfiguration configuration)
    {
        EnsureReady();
        // The answers (the mouse's, and the controller's configuration byte, which isn't the
        // mouse's: the keyboard's handler would take it) are read here, so no handler may run
        // meanwhile. The pin is ready before the controller's interrupt for the mouse is on, so
        // its first byte isn't lost (the controller sends no more until it's read).
        using (InterruptState.Disable())
        {
            if (!Ps2Controller.EnableAuxPort(interrupt: false))
                throw new InvalidOperationException("the PS/2 controller didn't enable its aux port");
            if (!Ps2Controller.WriteAux(SetDefaults))
                throw new InvalidOperationException("no mouse answers on the aux port");
            if (Ps2Controller.WriteAux(SetSampleRate) && Ps2Controller.WriteAux(200)
                && Ps2Controller.WriteAux(SetSampleRate) && Ps2Controller.WriteAux(100)
                && Ps2Controller.WriteAux(SetSampleRate) && Ps2Controller.WriteAux(80)
                && Ps2Controller.WriteAux(GetId) && Ps2Controller.ReadAux(out byte id) && id == 3)
            {
                s_packetSize = 4;
            }
            if (!Ps2Controller.WriteAux(EnableReporting))
                throw new InvalidOperationException("the mouse didn't start reporting");
            s_received = 0;
            pin.Configure(configuration);
            s_subscription = pin.Subscribe("ps2-mouse", OnInterrupt);
            if (!Ps2Controller.EnableAuxPort(interrupt: true))
                throw new InvalidOperationException("the PS/2 controller didn't enable the mouse's interrupt");
        }
    }

    /// <summary>The next event, if there is one.</summary>
    public static bool TryRead(out MouseEvent e)
    {
        int head = Volatile.Read(ref s_head);
        if (head == Volatile.Read(ref s_tail))
        {
            e = default;
            return false;
        }
        e = s_events[head];
        Volatile.Write(ref s_head, (head + 1) % s_events.Length);
        return true;
    }

    /// <summary>The next event: now if there's one, or when there is. Needs the event loop.</summary>
    public static Task<MouseEvent> ReadAsync()
    {
        EnsureReady();
        if (s_readers.Count == 0 && TryRead(out var e))
            return Task.FromResult(e);
        var reader = new TaskCompletionSource<MouseEvent>();
        s_readers.Add(reader);
        return reader.Task;
    }

    /// <summary>On the event loop: hands what's happened to the readers waiting.</summary>
    private static void CompleteReads()
    {
        while (s_readers.Count > 0 && TryRead(out var e))
        {
            var reader = s_readers[0];
            s_readers.RemoveAt(0);
            reader.TrySetResult(e);
        }
    }

    /// <summary>
    /// In the interrupt (so it mustn't allocate): one byte of a packet. The first byte always
    /// has bit 3 set: a byte without it where a packet should start is skipped, to get back in step.
    /// </summary>
    private static IrqResult OnInterrupt()
    {
        byte status = Port.In8(Ps2Controller.StatusPort);
        if ((status & (Ps2Controller.OutputFull | Ps2Controller.FromAux)) != (Ps2Controller.OutputFull | Ps2Controller.FromAux))
            return IrqResult.NotMine;
        byte value = Port.In8(Ps2Controller.DataPort);
        if (s_received == 0 && (value & 0x08) == 0)
            return IrqResult.Handled;
        s_packet[s_received++] = value;
        if (s_received < s_packetSize)
            return IrqResult.Handled;
        s_received = 0;

        // Flags: buttons (bits 0-2), the movements' sign bits (4, 5), overflow (6, 7).
        byte flags = s_packet[0];
        if ((flags & 0xC0) != 0)
            return IrqResult.Handled;
        int dx = s_packet[1] - ((flags & 0x10) != 0 ? 256 : 0);
        int dy = s_packet[2] - ((flags & 0x20) != 0 ? 256 : 0);
        // The wheel: a 4-bit signed number.
        int wheel = s_packetSize == 4 ? ((s_packet[3] & 0x0F) ^ 0x08) - 0x08 : 0;
        int tail = Volatile.Read(ref s_tail);
        int next = (tail + 1) % s_events.Length;
        if (next != Volatile.Read(ref s_head))
        {
            // The mouse counts up as up; a screen, down.
            s_events[tail] = new MouseEvent(dx, -dy, wheel, (MouseButtons)(flags & 7));
            Volatile.Write(ref s_tail, next);
            s_moved.Raise();
        }
        return IrqResult.Handled;
    }
}

/// <summary>Drives the PS/2 mouse the ACPI namespace describes: its _CRS lists its IRQ (its ports are the controller's, which the keyboard's device lists).</summary>
internal sealed class Ps2MouseDriver : Driver<AcpiDevice>
{
    private static readonly string[] s_ids = { "PNP0F13", "PNP0F03", "PNP0F0B", "PNP0F0E", "PNP0F12" };

    public override string Name => "ps2-mouse";

    protected override bool Matches(AcpiDevice device)
    {
        if (Mouse.Started)
            return false;
        foreach (string id in s_ids)
        {
            if (device.HasId(id))
                return true;
        }
        return false;
    }

    protected override Task StartAsync(AcpiDevice device)
    {
        IrqResource irq = null;
        foreach (var resource in device.Resources)
        {
            if (resource is IrqResource i)
            {
                irq = i;
                break;
            }
        }
        if (irq == null)
            throw new InvalidOperationException("its resources have no IRQ");
        var (pin, configuration) = irq.Resolve();
        Mouse.Start(pin, configuration);
        Serial.WriteLine($"csos: mouse: {device.Path}, {(Mouse.HasWheel ? "with a wheel" : "no wheel")}");
        return Task.CompletedTask;
    }
}
