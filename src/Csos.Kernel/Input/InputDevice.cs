using System.Threading;
using Csos.Kernel.Devices;
using Csos.Kernel.Tasks;

namespace Csos.Kernel.Input;

/// <summary>
/// A source of input (a keyboard, a mouse, a tablet): a node of the device tree, under the device it's
/// on. Its driver reports what happens, in its interrupt handler if it likes (ReportKey,
/// ReportRelative, ReportAbsolute, which don't allocate); the events wait in a ring buffer
/// until the event loop hands them on to <see cref="Keyboard"/> and <see cref="Pointer"/>,
/// which merge every device's. Its driver adds it with <see cref="InputDevices.Add"/> before
/// it reports anything.
/// </summary>
internal abstract class InputDevice : Device
{
    private enum EventKind : byte
    {
        Key,
        Relative,
        Absolute,
    }

    /// <summary>One event as reported: a key's; or a pointer's, which moved (X and Y are how far) or is somewhere (X and Y are where, from 0 to Pointer.AbsoluteMax).</summary>
    private struct Event
    {
        public EventKind Kind;
        public Key Key;
        public bool Pressed;
        public int X, Y, Wheel;
        public PointerButtons Buttons;
    }

    // The events reported and not yet handed on: a ring buffer, which the handler only writes
    // at _tail and the event loop only reads at _head.
    private readonly Event[] _events;
    private int _head, _tail;
    private readonly InterruptSignal _reported;
    private string _name = "";

    /// <summary>Gets reporting ready, for up to capacity events between turns of the event loop (more are lost). On the event loop: it allocates.</summary>
    protected InputDevice(int capacity = 128)
    {
        _events = new Event[capacity];
        _reported = new InterruptSignal(HandOn);
    }

    /// <summary>Its name, which InputDevices gives it: "input0".</summary>
    public override string Name => _name;

    /// <summary>Events lost to a full buffer.</summary>
    public ulong Lost { get; private set; }

    internal void SetName(string name) => _name = name;

    protected internal override void OnRemoved() => InputDevices.Remove(this);

    /// <summary>The key went down (or repeated) or up. Safe in an interrupt handler.</summary>
    protected void ReportKey(Key key, bool pressed) =>
        Report(new Event { Kind = EventKind.Key, Key = key, Pressed = pressed });

    /// <summary>A mouse moved by its counts (right and down are positive), or its buttons or wheel did. Safe in an interrupt handler.</summary>
    protected void ReportRelative(int deltaX, int deltaY, int wheel, PointerButtons buttons) =>
        Report(new Event { Kind = EventKind.Relative, X = deltaX, Y = deltaY, Wheel = wheel, Buttons = buttons });

    /// <summary>
    /// A tablet (or touchscreen) is at the position, from 0 to maxX and maxY (its range, from
    /// its left and top), and its buttons and wheel are as they say. Safe in an interrupt handler.
    /// </summary>
    protected void ReportAbsolute(int x, int y, int maxX, int maxY, int wheel, PointerButtons buttons) =>
        Report(new Event { Kind = EventKind.Absolute, X = ScaleAbsolute(x, maxX), Y = ScaleAbsolute(y, maxY), Wheel = wheel, Buttons = buttons });

    private static int ScaleAbsolute(int position, int max) =>
        max <= 0 || position <= 0 ? 0 : position >= max ? Pointer.AbsoluteMax : (int)((long)position * Pointer.AbsoluteMax / max);

    private void Report(in Event e)
    {
        int tail = _tail;
        int next = (tail + 1) % _events.Length;
        if (next == Volatile.Read(ref _head))
        {
            Lost++;
            return;
        }
        _events[tail] = e;
        Volatile.Write(ref _tail, next);
        _reported.Raise();
    }

    /// <summary>On the event loop: hands what's been reported on.</summary>
    private void HandOn()
    {
        int head = _head;
        while (head != Volatile.Read(ref _tail))
        {
            var e = _events[head];
            head = (head + 1) % _events.Length;
            Volatile.Write(ref _head, head);
            if (e.Kind == EventKind.Key)
                Keyboard.Deliver(e.Key, e.Pressed);
            else if (e.Kind == EventKind.Relative)
                Pointer.DeliverRelative(e.X, e.Y, e.Wheel, e.Buttons);
            else
                Pointer.DeliverAbsolute(e.X, e.Y, e.Wheel, e.Buttons);
        }
    }
}
