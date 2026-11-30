using System.Threading;
using System.Threading.Tasks;
using Csos.Kernel.Tasks;

namespace Csos.Kernel.Input;

/// <summary>
/// Every keyboard, as one: the keys they report, with the modifiers held down across all of
/// them, and what the keys type by the keymap, queued for ReadKeyAsync (at most 256 events no one
/// has read: more are dropped). Only the event loop touches it.
/// </summary>
internal static class Keyboard
{
    private static readonly AsyncQueue<KeyEvent> s_events = new(256);
    // Which keys are down, by Key: to tell a repeat from a press.
    private static readonly bool[] s_down = new bool[256];

    /// <summary>The modifiers held down and the locks on, now.</summary>
    public static KeyModifiers Modifiers { get; private set; }

    /// <summary>What keys type.</summary>
    public static Keymap Keymap { get; set; } = Keymap.UnitedStates;

    /// <summary>The next key event, if there is one.</summary>
    public static bool TryReadKey(out KeyEvent e) => s_events.TryTake(out e);

    /// <summary>The next key event: now if there's one, or when there is.</summary>
    public static Task<KeyEvent> ReadKeyAsync(CancellationToken cancellationToken = default) => s_events.TakeAsync(cancellationToken);

    /// <summary>The next character typed: the key events that type none are read, and skipped.</summary>
    public static async Task<char> ReadCharAsync(CancellationToken cancellationToken = default)
    {
        while (true)
        {
            var e = await ReadKeyAsync(cancellationToken);
            if (e.Character != '\0')
                return e.Character;
        }
    }

    /// <summary>On the event loop: an input device's key went down or up.</summary>
    internal static void Deliver(Key key, bool pressed)
    {
        bool repeat = pressed && s_down[(int)key];
        s_down[(int)key] = pressed;
        if (!repeat)
            Modifiers = Update(Modifiers, key, pressed);
        char c = pressed ? Keymap.Translate(key, Modifiers) : '\0';
        s_events.TryAdd(new KeyEvent(key, pressed, repeat, Modifiers, c));
    }

    /// <summary>The modifiers after the key went down or up: a modifier key's held while it's down; a lock key toggles its lock when it goes down.</summary>
    private static KeyModifiers Update(KeyModifiers modifiers, Key key, bool pressed)
    {
        var held = key switch
        {
            Key.LeftShift => KeyModifiers.LeftShift,
            Key.RightShift => KeyModifiers.RightShift,
            Key.LeftControl => KeyModifiers.LeftControl,
            Key.RightControl => KeyModifiers.RightControl,
            Key.LeftAlt => KeyModifiers.LeftAlt,
            Key.RightAlt => KeyModifiers.RightAlt,
            Key.LeftMeta => KeyModifiers.LeftMeta,
            Key.RightMeta => KeyModifiers.RightMeta,
            _ => KeyModifiers.None,
        };
        if (held != KeyModifiers.None)
            return pressed ? modifiers | held : modifiers & ~held;
        var lockKey = key switch
        {
            Key.CapsLock => KeyModifiers.CapsLock,
            Key.NumLock => KeyModifiers.NumLock,
            Key.ScrollLock => KeyModifiers.ScrollLock,
            _ => KeyModifiers.None,
        };
        return pressed ? modifiers ^ lockKey : modifiers;
    }
}
