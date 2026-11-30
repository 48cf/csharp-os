namespace Csos.Kernel.Input;

/// <summary>
/// What keys type: for each, its character, and its character with shift. Caps lock shifts
/// letters; num lock has the keypad's digits and point type; control has a letter (or @ [ \ ]
/// ^ _) type its control character.
/// </summary>
internal sealed class Keymap
{
    private readonly char[] _normal = new char[256], _shifted = new char[256];

    public Keymap(string name) => Name = name;

    public string Name { get; }

    /// <summary>The US layout.</summary>
    public static Keymap UnitedStates { get; } = CreateUnitedStates();

    /// <summary>Has the key type the characters, without shift and with it.</summary>
    public void Map(Key key, char normal, char shifted)
    {
        _normal[(int)key] = normal;
        _shifted[(int)key] = shifted;
    }

    /// <summary>What the key types with the modifiers: '\0' if nothing.</summary>
    public char Translate(Key key, KeyModifiers modifiers)
    {
        if (key is >= Key.Keypad1 and <= Key.KeypadPeriod && (modifiers & KeyModifiers.NumLock) == 0)
            return '\0';
        char normal = _normal[(int)key];
        bool shift = (modifiers & KeyModifiers.Shift) != 0;
        if ((modifiers & KeyModifiers.CapsLock) != 0 && char.IsLetter(normal))
            shift = !shift;
        char c = shift ? _shifted[(int)key] : normal;
        if ((modifiers & KeyModifiers.Control) != 0)
        {
            char upper = char.ToUpper(c);
            if (upper is >= '@' and <= '_')
                return (char)(upper & 0x1F);
        }
        return c;
    }

    private static Keymap CreateUnitedStates()
    {
        var map = new Keymap("us");
        for (Key key = Key.A; key <= Key.Z; key++)
        {
            char letter = (char)('a' + (key - Key.A));
            map.Map(key, letter, char.ToUpper(letter));
        }
        const string digits = "1234567890", shiftedDigits = "!@#$%^&*()";
        for (int i = 0; i < 10; i++)
        {
            map.Map((Key)((int)Key.D1 + i), digits[i], shiftedDigits[i]);
            map.Map((Key)((int)Key.Keypad1 + i), digits[i], digits[i]);
        }
        map.Map(Key.Enter, '\n', '\n');
        map.Map(Key.Escape, '\x1b', '\x1b');
        map.Map(Key.Backspace, '\b', '\b');
        map.Map(Key.Tab, '\t', '\t');
        map.Map(Key.Space, ' ', ' ');
        map.Map(Key.Minus, '-', '_');
        map.Map(Key.Equals, '=', '+');
        map.Map(Key.LeftBracket, '[', '{');
        map.Map(Key.RightBracket, ']', '}');
        map.Map(Key.Backslash, '\\', '|');
        map.Map(Key.NonUsHash, '\\', '|');
        map.Map(Key.Semicolon, ';', ':');
        map.Map(Key.Apostrophe, '\'', '"');
        map.Map(Key.Grave, '`', '~');
        map.Map(Key.Comma, ',', '<');
        map.Map(Key.Period, '.', '>');
        map.Map(Key.Slash, '/', '?');
        map.Map(Key.NonUsBackslash, '\\', '|');
        map.Map(Key.KeypadSlash, '/', '/');
        map.Map(Key.KeypadAsterisk, '*', '*');
        map.Map(Key.KeypadMinus, '-', '-');
        map.Map(Key.KeypadPlus, '+', '+');
        map.Map(Key.KeypadEnter, '\n', '\n');
        map.Map(Key.KeypadPeriod, '.', '.');
        return map;
    }
}
