using System.Collections;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

namespace System;

// _firstChar is only ever addressed by csosc and the runtime.
#pragma warning disable CS0169, CS0649, CS0824 // CS0824: the extern constructors, see StringConstructors in csosc

/// <summary>
/// An immutable UTF-16 string. Its characters are stored inline after the length, starting at
/// _firstChar, with a '\0' after them, so a string is one allocation sized by csosc and the
/// runtime. Comparisons are ordinal (by character code) and case changes ASCII-only: there are
/// no cultures.
/// </summary>
public sealed unsafe class String : IEquatable<string>, IComparable<string>, IComparable, IEnumerable<char>
{
    public static readonly string Empty = "";

    private readonly int _length;
    private char _firstChar;

    public int Length => _length;

    /// <summary>The character at the index.</summary>
    public char this[int index]
    {
        get
        {
            if ((uint)index >= (uint)_length)
                throw new IndexOutOfRangeException();
            fixed (char* chars = &_firstChar)
                return chars[index];
        }
    }

    /// <summary>A new string of length characters, all '\0', to fill in.</summary>
    [Intrinsic]
    internal static extern string FastAllocateString(int length);

    /// <summary>What C#'s fixed (char* p = s) pins: the first character.</summary>
    public ref readonly char GetPinnableReference() => ref _firstChar;

    // Constructors: csosc calls the static Ctor method next to each instead.
    public extern String(char[] value);
    public extern String(char[] value, int startIndex, int length);
    public extern String(char c, int count);
    public extern String(char* value);
    public extern String(char* value, int startIndex, int length);
    public extern String(ReadOnlySpan<char> value);

    private static string Ctor(char[] value) => value == null ? Empty : Ctor(value, 0, value.Length);

    private static string Ctor(char[] value, int startIndex, int length)
    {
        if (value == null)
            throw new ArgumentNullException(nameof(value));
        if (startIndex < 0 || length < 0 || startIndex > value.Length - length)
            throw new ArgumentOutOfRangeException(nameof(startIndex));
        fixed (char* chars = value)
            return Ctor(chars, startIndex, length);
    }

    private static string Ctor(char c, int count)
    {
        if (count < 0)
            throw new ArgumentOutOfRangeException(nameof(count));
        string result = FastAllocateString(count);
        fixed (char* chars = result)
        {
            for (int i = 0; i < count; i++)
                chars[i] = c;
        }
        return result;
    }

    private static string Ctor(char* value)
    {
        if (value == null)
            return Empty;
        int length = 0;
        while (value[length] != '\0')
            length++;
        return Ctor(value, 0, length);
    }

    private static string Ctor(char* value, int startIndex, int length)
    {
        if (length < 0 || startIndex < 0)
            throw new ArgumentOutOfRangeException(length < 0 ? nameof(length) : nameof(startIndex));
        if (length == 0)
            return Empty;
        string result = FastAllocateString(length);
        fixed (char* chars = result)
        {
            for (int i = 0; i < length; i++)
                chars[i] = value[startIndex + i];
        }
        return result;
    }

    private static string Ctor(ReadOnlySpan<char> value)
    {
        if (value.Length == 0)
            return Empty;
        string result = FastAllocateString(value.Length);
        fixed (char* chars = result)
        {
            for (int i = 0; i < value.Length; i++)
                chars[i] = value[i];
        }
        return result;
    }

    public static bool IsNullOrEmpty(string value) => value == null || value.Length == 0;

    public static bool IsNullOrWhiteSpace(string value)
    {
        if (value == null)
            return true;
        for (int i = 0; i < value.Length; i++)
        {
            if (!char.IsWhiteSpace(value[i]))
                return false;
        }
        return true;
    }

    // Concatenation: what C#'s + on strings compiles to. Null is the empty string.

    public static string Concat(string str0, string str1)
    {
        if (IsNullOrEmpty(str0))
            return str1 ?? Empty;
        if (IsNullOrEmpty(str1))
            return str0;
        string result = FastAllocateString(str0.Length + str1.Length);
        CopyInto(result, 0, str0);
        CopyInto(result, str0.Length, str1);
        return result;
    }

    public static string Concat(string str0, string str1, string str2) => Concat(Concat(str0, str1), str2);

    public static string Concat(string str0, string str1, string str2, string str3) => Concat(Concat(str0, str1), Concat(str2, str3));

    public static string Concat(params string[] values)
    {
        if (values == null)
            throw new ArgumentNullException(nameof(values));
        int length = 0;
        for (int i = 0; i < values.Length; i++)
        {
            if (values[i] != null)
                length += values[i].Length;
        }
        string result = FastAllocateString(length);
        int at = 0;
        for (int i = 0; i < values.Length; i++)
        {
            if (values[i] != null)
            {
                CopyInto(result, at, values[i]);
                at += values[i].Length;
            }
        }
        return result;
    }

    public static string Concat(object arg0) => arg0?.ToString() ?? Empty;
    public static string Concat(object arg0, object arg1) => Concat(arg0?.ToString(), arg1?.ToString());
    public static string Concat(object arg0, object arg1, object arg2) => Concat(arg0?.ToString(), arg1?.ToString(), arg2?.ToString());

    public static string Concat(params object[] args)
    {
        if (args == null)
            throw new ArgumentNullException(nameof(args));
        var strings = new string[args.Length];
        for (int i = 0; i < args.Length; i++)
            strings[i] = args[i]?.ToString();
        return Concat(strings);
    }

    /// <summary>The values, with the separator between each two.</summary>
    public static string Join(string separator, params string[] value)
    {
        if (value == null)
            throw new ArgumentNullException(nameof(value));
        if (value.Length == 0)
            return Empty;
        var parts = new string[value.Length * 2 - 1];
        for (int i = 0; i < value.Length; i++)
        {
            parts[i * 2] = value[i];
            if (i > 0)
                parts[i * 2 - 1] = separator;
        }
        return Concat(parts);
    }

    public static string Join(string separator, params object[] values)
    {
        if (values == null)
            throw new ArgumentNullException(nameof(values));
        var strings = new string[values.Length];
        for (int i = 0; i < values.Length; i++)
            strings[i] = values[i]?.ToString();
        return Join(separator, strings);
    }

    /// <summary>Copies source's characters into the new string result, from index on.</summary>
    private static void CopyInto(string result, int index, string source)
    {
        fixed (char* to = result)
        fixed (char* from = source)
        {
            for (int i = 0; i < source.Length; i++)
                to[index + i] = from[i];
        }
    }

    // Formatting: "{index[,alignment][:format]}" items, with {{ and }} for braces.

    public static string Format(string format, object arg0) => Format(format, new[] { arg0 });
    public static string Format(string format, object arg0, object arg1) => Format(format, new[] { arg0, arg1 });
    public static string Format(string format, object arg0, object arg1, object arg2) => Format(format, new[] { arg0, arg1, arg2 });

    public static string Format(string format, params object[] args)
    {
        if (format == null)
            throw new ArgumentNullException(nameof(format));
        var builder = new DefaultInterpolatedStringHandler(format.Length, args.Length);
        int i = 0;
        while (i < format.Length)
        {
            char c = format[i++];
            if (c == '}')
            {
                if (i < format.Length && format[i] == '}')
                    i++;
                else
                    throw new FormatException("Input string was not in a correct format.");
                builder.AppendFormatted('}');
                continue;
            }
            if (c != '{')
            {
                builder.AppendFormatted(c);
                continue;
            }
            if (i < format.Length && format[i] == '{')
            {
                i++;
                builder.AppendFormatted('{');
                continue;
            }

            int index = ReadNumber(format, ref i);
            int alignment = 0;
            string itemFormat = null;
            if (i < format.Length && format[i] == ',')
            {
                i++;
                bool negative = i < format.Length && format[i] == '-';
                if (negative)
                    i++;
                alignment = ReadNumber(format, ref i);
                if (negative)
                    alignment = -alignment;
            }
            if (i < format.Length && format[i] == ':')
            {
                int start = ++i;
                while (i < format.Length && format[i] != '}')
                    i++;
                itemFormat = format.Substring(start, i - start);
            }
            if (i >= format.Length || format[i] != '}' || index >= args.Length)
                throw new FormatException("Input string was not in a correct format.");
            i++;
            builder.AppendFormatted(args[index], alignment, itemFormat);
        }
        return builder.ToStringAndClear();
    }

    private static int ReadNumber(string text, ref int i)
    {
        int start = i;
        int value = 0;
        while (i < text.Length && char.IsDigit(text[i]))
            value = value * 10 + (text[i++] - '0');
        if (i == start)
            throw new FormatException("Input string was not in a correct format.");
        return value;
    }

    // Comparison.

    public static bool Equals(string a, string b)
    {
        if ((object)a == b)
            return true;
        if (a is null || b is null || a.Length != b.Length)
            return false;
        fixed (char* x = a)
        fixed (char* y = b)
        {
            for (int i = 0; i < a.Length; i++)
            {
                if (x[i] != y[i])
                    return false;
            }
        }
        return true;
    }

    public static bool operator ==(string a, string b) => Equals(a, b);
    public static bool operator !=(string a, string b) => !Equals(a, b);
    public bool Equals(string value) => Equals(this, value);
    public override bool Equals(object obj) => obj is string other && Equals(this, other);

    /// <summary>FNV-1a over the characters.</summary>
    public override int GetHashCode()
    {
        uint hash = 2166136261;
        fixed (char* chars = this)
        {
            for (int i = 0; i < _length; i++)
                hash = (hash ^ chars[i]) * 16777619;
        }
        return (int)hash;
    }

    /// <summary>Compares by character code; null comes first.</summary>
    public static int CompareOrdinal(string strA, string strB)
    {
        if ((object)strA == strB)
            return 0;
        if (strA is null)
            return -1;
        if (strB is null)
            return 1;
        int length = strA.Length < strB.Length ? strA.Length : strB.Length;
        for (int i = 0; i < length; i++)
        {
            if (strA[i] != strB[i])
                return strA[i] - strB[i];
        }
        return strA.Length - strB.Length;
    }

    public static int Compare(string strA, string strB) => CompareOrdinal(strA, strB);
    public int CompareTo(string strB) => CompareOrdinal(this, strB);
    public int CompareTo(object value) => value == null ? 1 : value is string other ? CompareOrdinal(this, other) : throw new ArgumentException("Object must be of type String.");

    // Searching.

    public int IndexOf(char value) => IndexOf(value, 0);

    public int IndexOf(char value, int startIndex)
    {
        if ((uint)startIndex > (uint)_length)
            throw new ArgumentOutOfRangeException(nameof(startIndex));
        for (int i = startIndex; i < _length; i++)
        {
            if (this[i] == value)
                return i;
        }
        return -1;
    }

    public int IndexOf(string value) => IndexOf(value, 0);

    public int IndexOf(string value, int startIndex)
    {
        if (value == null)
            throw new ArgumentNullException(nameof(value));
        if ((uint)startIndex > (uint)_length)
            throw new ArgumentOutOfRangeException(nameof(startIndex));
        for (int i = startIndex; i + value.Length <= _length; i++)
        {
            if (MatchesAt(i, value))
                return i;
        }
        return -1;
    }

    public int LastIndexOf(char value)
    {
        for (int i = _length - 1; i >= 0; i--)
        {
            if (this[i] == value)
                return i;
        }
        return -1;
    }

    public int LastIndexOf(string value)
    {
        if (value == null)
            throw new ArgumentNullException(nameof(value));
        for (int i = _length - value.Length; i >= 0; i--)
        {
            if (MatchesAt(i, value))
                return i;
        }
        return -1;
    }

    public bool Contains(char value) => IndexOf(value) >= 0;
    public bool Contains(string value) => IndexOf(value) >= 0;

    public bool StartsWith(string value)
    {
        if (value == null)
            throw new ArgumentNullException(nameof(value));
        return value.Length <= _length && MatchesAt(0, value);
    }

    public bool EndsWith(string value)
    {
        if (value == null)
            throw new ArgumentNullException(nameof(value));
        return value.Length <= _length && MatchesAt(_length - value.Length, value);
    }

    public bool StartsWith(char value) => _length > 0 && this[0] == value;
    public bool EndsWith(char value) => _length > 0 && this[_length - 1] == value;

    private bool MatchesAt(int index, string value)
    {
        for (int j = 0; j < value.Length; j++)
        {
            if (this[index + j] != value[j])
                return false;
        }
        return true;
    }

    // New strings from this one.

    public string Substring(int startIndex) => Substring(startIndex, _length - startIndex);

    public string Substring(int startIndex, int length)
    {
        if (startIndex < 0 || startIndex > _length)
            throw new ArgumentOutOfRangeException(nameof(startIndex));
        if (length < 0 || startIndex > _length - length)
            throw new ArgumentOutOfRangeException(nameof(length));
        if (length == _length)
            return this;
        fixed (char* chars = this)
            return new string(chars, startIndex, length);
    }

    public string Replace(char oldChar, char newChar)
    {
        if (IndexOf(oldChar) < 0)
            return this;
        string result = FastAllocateString(_length);
        fixed (char* to = result)
        {
            for (int i = 0; i < _length; i++)
                to[i] = this[i] == oldChar ? newChar : this[i];
        }
        return result;
    }

    public string Replace(string oldValue, string newValue)
    {
        if (oldValue == null)
            throw new ArgumentNullException(nameof(oldValue));
        if (oldValue.Length == 0)
            throw new ArgumentException("String cannot be of zero length.", nameof(oldValue));
        int found = IndexOf(oldValue);
        if (found < 0)
            return this;
        var parts = new System.Collections.Generic.List<string>();
        int start = 0;
        while (found >= 0)
        {
            parts.Add(Substring(start, found - start));
            parts.Add(newValue);
            start = found + oldValue.Length;
            found = IndexOf(oldValue, start);
        }
        parts.Add(Substring(start));
        return Concat(parts.ToArray());
    }

    public string ToUpperInvariant() => MapCharacters(true);
    public string ToLowerInvariant() => MapCharacters(false);
    public string ToUpper() => MapCharacters(true);
    public string ToLower() => MapCharacters(false);

    private string MapCharacters(bool upper)
    {
        string result = FastAllocateString(_length);
        fixed (char* to = result)
        {
            for (int i = 0; i < _length; i++)
                to[i] = upper ? char.ToUpper(this[i]) : char.ToLower(this[i]);
        }
        return result;
    }

    public string Trim() => TrimCore(true, true);
    public string TrimStart() => TrimCore(true, false);
    public string TrimEnd() => TrimCore(false, true);

    private string TrimCore(bool start, bool end)
    {
        int first = 0, last = _length - 1;
        if (start)
        {
            while (first <= last && char.IsWhiteSpace(this[first]))
                first++;
        }
        if (end)
        {
            while (last >= first && char.IsWhiteSpace(this[last]))
                last--;
        }
        return Substring(first, last - first + 1);
    }

    public string PadLeft(int totalWidth, char paddingChar = ' ') =>
        totalWidth <= _length ? this : Concat(new string(paddingChar, totalWidth - _length), this);

    public string PadRight(int totalWidth, char paddingChar = ' ') =>
        totalWidth <= _length ? this : Concat(this, new string(paddingChar, totalWidth - _length));

    /// <summary>The parts of the string between the separators (empty ones included).</summary>
    public string[] Split(char separator)
    {
        int count = 1;
        for (int i = 0; i < _length; i++)
        {
            if (this[i] == separator)
                count++;
        }
        var parts = new string[count];
        int part = 0, start = 0;
        for (int i = 0; i <= _length; i++)
        {
            if (i == _length || this[i] == separator)
            {
                parts[part++] = Substring(start, i - start);
                start = i + 1;
            }
        }
        return parts;
    }

    public char[] ToCharArray()
    {
        var result = new char[_length];
        for (int i = 0; i < _length; i++)
            result[i] = this[i];
        return result;
    }

    public override string ToString() => this;

    public ReadOnlySpan<char> AsSpan() => new ReadOnlySpan<char>(ref Unsafe.AsRef<char>(Unsafe.AsPointer(ref _firstChar)), _length);

    public static implicit operator ReadOnlySpan<char>(string value) => value == null ? default : value.AsSpan();

    public CharEnumerator GetEnumerator() => new CharEnumerator(this);
    IEnumerator<char> IEnumerable<char>.GetEnumerator() => new CharEnumerator(this);
    IEnumerator IEnumerable.GetEnumerator() => new CharEnumerator(this);
}

/// <summary>Goes through a string's characters.</summary>
public sealed class CharEnumerator : IEnumerator<char>
{
    private readonly string _string;
    private int _index = -1;

    internal CharEnumerator(string value) => _string = value;

    public char Current => _string[_index];
    object IEnumerator.Current => Current;
    public bool MoveNext() => ++_index < _string.Length;
    public void Reset() => _index = -1;
    public void Dispose() { }
}
