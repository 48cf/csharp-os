using System;
using System.Threading;
using System.Threading.Tasks;
using Csos.Kernel.Tasks;

namespace Csos.Kernel.Input;

/// <summary>
/// Every pointing device, as one pointer: mice move it, tablets put it where they say, within its
/// bounds (the screen's, say). What they report is queued for ReadAsync, with where the pointer
/// is then (at most 256 events no one has read: more are dropped). Only the event loop touches it.
/// </summary>
internal static class Pointer
{
    /// <summary>The far end of the range absolute positions are reported in, from 0: InputDevice scales a device's range to it.</summary>
    public const int AbsoluteMax = 0xFFFF;

    private static readonly AsyncQueue<PointerEvent> s_events = new(256);

    /// <summary>Its bounds: X is from 0 to Width - 1, Y from 0 to Height - 1.</summary>
    public static int Width { get; private set; } = 1024;
    public static int Height { get; private set; } = 768;

    /// <summary>Where it is.</summary>
    public static int X { get; private set; }
    public static int Y { get; private set; }

    /// <summary>The buttons down, as the device that last reported says.</summary>
    public static PointerButtons Buttons { get; private set; }

    /// <summary>Has it move within new bounds (it's moved into them, if it's outside).</summary>
    public static void SetBounds(int width, int height)
    {
        if (width <= 0 || height <= 0)
            throw new ArgumentOutOfRangeException(nameof(width), $"bounds of {width}x{height}");
        Width = width;
        Height = height;
        X = Clamp(X, width);
        Y = Clamp(Y, height);
    }

    /// <summary>The next event, if there is one.</summary>
    public static bool TryRead(out PointerEvent e) => s_events.TryTake(out e);

    /// <summary>The next event: now if there's one, or when there is.</summary>
    public static Task<PointerEvent> ReadAsync(CancellationToken cancellationToken = default) => s_events.TakeAsync(cancellationToken);

    /// <summary>On the event loop: a mouse moved by its counts (or its buttons or wheel did).</summary>
    internal static void DeliverRelative(int deltaX, int deltaY, int wheel, PointerButtons buttons)
    {
        X = Clamp(X + deltaX, Width);
        Y = Clamp(Y + deltaY, Height);
        Deliver(new PointerEvent(false, X, Y, deltaX, deltaY, wheel, buttons));
    }

    /// <summary>On the event loop: a tablet is at the position, from 0 to AbsoluteMax each way.</summary>
    internal static void DeliverAbsolute(int x, int y, int wheel, PointerButtons buttons)
    {
        int newX = Scale(x, Width), newY = Scale(y, Height);
        int deltaX = newX - X, deltaY = newY - Y;
        X = newX;
        Y = newY;
        Deliver(new PointerEvent(true, X, Y, deltaX, deltaY, wheel, buttons));
    }

    private static void Deliver(PointerEvent e)
    {
        Buttons = e.Buttons;
        s_events.TryAdd(e);
    }

    private static int Scale(int position, int size) => (int)((long)Clamp(position, AbsoluteMax + 1) * (size - 1) / AbsoluteMax);

    private static int Clamp(int value, int size) => value < 0 ? 0 : value >= size ? size - 1 : value;
}
