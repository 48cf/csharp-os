using System;

namespace Csos.Kernel.Input;

/// <summary>The modifier keys held down, and the locks on, when a key went down or up.</summary>
[Flags]
internal enum KeyModifiers : ushort
{
    None = 0,
    LeftShift = 1 << 0,
    RightShift = 1 << 1,
    LeftControl = 1 << 2,
    RightControl = 1 << 3,
    LeftAlt = 1 << 4,
    RightAlt = 1 << 5,
    LeftMeta = 1 << 6,
    RightMeta = 1 << 7,
    CapsLock = 1 << 8,
    NumLock = 1 << 9,
    ScrollLock = 1 << 10,

    // Either of a pair.
    Shift = LeftShift | RightShift,
    Control = LeftControl | RightControl,
    Alt = LeftAlt | RightAlt,
    Meta = LeftMeta | RightMeta,
}

/// <summary>
/// A key went down (again, if it's held and repeating) or up: with the modifiers then, and the
/// character it types by the keymap ('\0' if it types none, as when it goes up).
/// </summary>
internal readonly struct KeyEvent(Key key, bool pressed, bool repeat, KeyModifiers modifiers, char character)
{
    public Key Key { get; } = key;
    public bool Pressed { get; } = pressed;
    /// <summary>Whether it's pressed again without having been released: the keyboard repeating a held key.</summary>
    public bool Repeat { get; } = repeat;
    public KeyModifiers Modifiers { get; } = modifiers;
    public char Character { get; } = character;
}
