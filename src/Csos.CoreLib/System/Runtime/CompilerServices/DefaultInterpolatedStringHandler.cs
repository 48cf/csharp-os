namespace System.Runtime.CompilerServices;

/// <summary>
/// What C# builds interpolated strings ($"x = {x}") with: each literal part and formatted
/// value is appended to a buffer, which becomes the string at the end.
/// </summary>
[InterpolatedStringHandler]
public struct DefaultInterpolatedStringHandler
{
    private char[] _buffer;
    private int _length;

    public DefaultInterpolatedStringHandler(int literalLength, int formattedCount)
    {
        _buffer = new char[literalLength + formattedCount * 11 + 1];
        _length = 0;
    }

    public void AppendLiteral(string value) => AppendString(value);

    public void AppendFormatted(string value) => AppendString(value);

    public void AppendFormatted(char value)
    {
        Grow(1);
        _buffer[_length++] = value;
    }

    public void AppendFormatted<T>(T value)
    {
        if (value != null)
            AppendString(value.ToString());
    }

    public void AppendFormatted<T>(T value, string format) => AppendFormatted(value, 0, format);

    public void AppendFormatted<T>(T value, int alignment) => AppendFormatted(value, alignment, null);

    /// <summary>The value formatted, padded with spaces to alignment characters: on the left if it's positive, on the right if it's negative.</summary>
    public void AppendFormatted<T>(T value, int alignment, string format)
    {
        string text = null;
        if (value != null)
            text = format != null && value is IFormattable formattable ? formattable.ToString(format, null) : value.ToString();
        text ??= "";
        int width = alignment < 0 ? -alignment : alignment;
        if (alignment > 0)
            AppendPadding(width - text.Length);
        AppendString(text);
        if (alignment < 0)
            AppendPadding(width - text.Length);
    }

    /// <summary>The string built so far, and starts over.</summary>
    public string ToStringAndClear()
    {
        string result = _buffer == null ? "" : new string(_buffer, 0, _length);
        _length = 0;
        return result;
    }

    public override string ToString() => _buffer == null ? "" : new string(_buffer, 0, _length);

    private void AppendString(string value)
    {
        if (value == null)
            return;
        Grow(value.Length);
        for (int i = 0; i < value.Length; i++)
            _buffer[_length + i] = value[i];
        _length += value.Length;
    }

    private void AppendPadding(int count)
    {
        if (count <= 0)
            return;
        Grow(count);
        for (int i = 0; i < count; i++)
            _buffer[_length++] = ' ';
    }

    /// <summary>Makes room for count more characters.</summary>
    private void Grow(int count)
    {
        _buffer ??= new char[16];
        if (_length + count <= _buffer.Length)
            return;
        int size = _buffer.Length * 2;
        if (size < _length + count)
            size = _length + count;
        var bigger = new char[size];
        for (int i = 0; i < _length; i++)
            bigger[i] = _buffer[i];
        _buffer = bigger;
    }
}
