using System;

namespace Csos.Kernel.Input;

[Flags]
internal enum PointerButtons : byte
{
    None = 0,
    Left = 1,
    Right = 2,
    Middle = 4,
}

/// <summary>
/// What a pointing device did: a mouse, which moves relatively, or a tablet or touchscreen,
/// which says where it is. Either way, it has where the pointer is now, in
/// <see cref="Pointer"/>'s bounds, and how far it moved: as the mouse counted it (unbounded:
/// a mouse can keep moving left at the bounds' edge), or as the position changed. Right and
/// down are positive, as on a screen.
/// </summary>
internal readonly struct PointerEvent(bool absolute, int x, int y, int deltaX, int deltaY, int wheel, PointerButtons buttons)
{
    /// <summary>Whether the device said where it is (a tablet's), rather than how far it moved (a mouse's).</summary>
    public bool Absolute { get; } = absolute;
    public int X { get; } = x;
    public int Y { get; } = y;
    public int DeltaX { get; } = deltaX;
    public int DeltaY { get; } = deltaY;
    /// <summary>Wheel clicks: positive is towards the user (scrolling down). Always 0 without a wheel.</summary>
    public int Wheel { get; } = wheel;
    /// <summary>The buttons down on the device.</summary>
    public PointerButtons Buttons { get; } = buttons;
}
