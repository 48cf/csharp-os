namespace Csos.Acpi;

public sealed partial class AmlInterpreter
{
    /// <summary>
    /// The implicit conversion to an integer: a buffer's first bytes (little-endian), a string's
    /// leading hexadecimal digits.
    /// </summary>
    private ulong ConvertToInteger(AmlObject value)
    {
        switch (value)
        {
            case AmlInteger i:
                return i.Value;
            case AmlBuffer b:
            {
                ulong result = 0;
                for (int n = 0; n < b.Data.Length && n < IntegerBytes; n++)
                    result |= (ulong)b.Data[n] << (8 * n);
                return result;
            }
            case AmlString s:
                return ParseInteger(s.Value, hexadecimal: true);
            case AmlFieldUnit field:
                return ConvertToInteger(ReadField(field));
            case AmlBufferField field:
                return ConvertToInteger(ReadBufferField(field));
            case null:
                throw new AmlException("an uninitialized value where an integer is wanted");
            default:
                throw new AmlException($"a {value.Type} where an integer is wanted");
        }
    }

    /// <summary>ToInteger: as the implicit conversion, but a string is decimal unless it starts with 0x.</summary>
    private ulong ExplicitToInteger(AmlObject value)
    {
        if (value is not AmlString s)
            return ConvertToInteger(value);
        string text = s.Value.Trim();
        bool hex = text.Length > 1 && text[0] == '0' && (text[1] == 'x' || text[1] == 'X');
        return ParseInteger(text, hex);
    }

    private ulong ParseInteger(string text, bool hexadecimal)
    {
        int i = 0;
        while (i < text.Length && text[i] == ' ')
            i++;
        if (hexadecimal && i + 1 < text.Length && text[i] == '0' && (text[i + 1] == 'x' || text[i + 1] == 'X'))
            i += 2;
        ulong result = 0;
        for (; i < text.Length; i++)
        {
            char c = text[i];
            int digit = c >= '0' && c <= '9' ? c - '0'
                : hexadecimal && c >= 'a' && c <= 'f' ? c - 'a' + 10
                : hexadecimal && c >= 'A' && c <= 'F' ? c - 'A' + 10
                : -1;
            if (digit < 0)
                break;
            result = result * (hexadecimal ? 16UL : 10UL) + (ulong)digit;
        }
        return result & Ones;
    }

    /// <summary>The implicit conversion to bytes: an integer's (little-endian, as wide as integers), a string's characters and its terminating null.</summary>
    private byte[] ConvertToBuffer(AmlObject value)
    {
        switch (value)
        {
            case AmlBuffer b:
                return b.Data;
            case AmlInteger i:
                return IntegerBytesOf(i.Value);
            case AmlString s:
            {
                var bytes = new byte[s.Value.Length + 1];
                for (int n = 0; n < s.Value.Length; n++)
                    bytes[n] = (byte)s.Value[n];
                return bytes;
            }
            case AmlFieldUnit field:
                return ConvertToBuffer(ReadField(field));
            case AmlBufferField field:
                return ConvertToBuffer(ReadBufferField(field));
            case null:
                throw new AmlException("an uninitialized value where a buffer is wanted");
            default:
                throw new AmlException($"a {value.Type} where a buffer is wanted");
        }
    }

    private byte[] IntegerBytesOf(ulong value)
    {
        var bytes = new byte[IntegerBytes];
        for (int n = 0; n < bytes.Length; n++)
            bytes[n] = (byte)(value >> (8 * n));
        return bytes;
    }

    /// <summary>The implicit conversion to a string: an integer in hexadecimal (as many digits as integers are wide), a buffer's bytes in hexadecimal.</summary>
    private string ConvertToString(AmlObject value)
    {
        switch (value)
        {
            case AmlString s:
                return s.Value;
            case AmlInteger i:
                return i.Value.ToString("X" + (IntegerBytes * 2));
            case AmlBuffer b:
            {
                var parts = new string[b.Data.Length];
                for (int n = 0; n < parts.Length; n++)
                    parts[n] = b.Data[n].ToString("X2");
                return string.Join(" ", parts);
            }
            case AmlFieldUnit field:
                return ConvertToString(ReadField(field));
            case AmlBufferField field:
                return ConvertToString(ReadBufferField(field));
            case null:
                throw new AmlException("an uninitialized value where a string is wanted");
            default:
                throw new AmlException($"a {value.Type} where a string is wanted");
        }
    }

    private static string ToDecimalString(AmlObject value)
    {
        switch (value)
        {
            case AmlInteger i:
                return i.Value.ToString();
            case AmlBuffer b:
            {
                var parts = new string[b.Data.Length];
                for (int n = 0; n < parts.Length; n++)
                    parts[n] = b.Data[n].ToString();
                return string.Join(",", parts);
            }
            case AmlString s:
                return s.Value;
            default:
                throw new AmlException($"ToDecimalString of a {value.Type}");
        }
    }

    private static string ToHexString(AmlObject value)
    {
        switch (value)
        {
            case AmlInteger i:
                return "0x" + i.Value.ToString("X");
            case AmlBuffer b:
            {
                var parts = new string[b.Data.Length];
                for (int n = 0; n < parts.Length; n++)
                    parts[n] = "0x" + b.Data[n].ToString("X2");
                return string.Join(",", parts);
            }
            case AmlString s:
                return s.Value;
            default:
                throw new AmlException($"ToHexString of a {value.Type}");
        }
    }

    /// <summary>Compares as LEqual and friends do: in the first operand's type (integer, string or buffer), the second converted to it.</summary>
    private int Compare(AmlObject a, AmlObject b)
    {
        switch (a)
        {
            case AmlInteger i:
            {
                ulong other = ConvertToInteger(b);
                return i.Value < other ? -1 : i.Value > other ? 1 : 0;
            }
            case AmlString s:
            {
                int c = string.CompareOrdinal(s.Value, ConvertToString(b));
                return c < 0 ? -1 : c > 0 ? 1 : 0;
            }
            case AmlBuffer buffer:
            {
                byte[] x = buffer.Data, y = ConvertToBuffer(b);
                for (int n = 0; n < x.Length && n < y.Length; n++)
                {
                    if (x[n] != y[n])
                        return x[n] < y[n] ? -1 : 1;
                }
                return x.Length < y.Length ? -1 : x.Length > y.Length ? 1 : 0;
            }
            case AmlFieldUnit or AmlBufferField:
                return Compare(Integer(ConvertToInteger(a)), b);
            default:
                throw new AmlException($"comparing a {a?.Type}");
        }
    }

    /// <summary>Concatenate: in the first operand's type. Two integers make a buffer.</summary>
    private AmlObject Concatenate(AmlObject a, AmlObject b)
    {
        switch (a)
        {
            case AmlInteger i:
                return new AmlBuffer(Join(IntegerBytesOf(i.Value), IntegerBytesOf(ConvertToInteger(b))));
            case AmlString s:
                return new AmlString(s.Value + ConvertToString(b));
            case AmlBuffer buffer:
                return new AmlBuffer(Join(buffer.Data, ConvertToBuffer(b)));
            default:
                throw new AmlException($"Concatenate a {a.Type}");
        }
    }

    /// <summary>ConcatenateResTemplate: the first template's descriptors, the second's, and one end tag (with a zero checksum).</summary>
    private static AmlBuffer ConcatenateResources(byte[] a, byte[] b)
    {
        int aLength = ResourceDataLength(a);
        int bLength = ResourceDataLength(b);
        var result = new byte[aLength + bLength + 2];
        for (int i = 0; i < aLength; i++)
            result[i] = a[i];
        for (int i = 0; i < bLength; i++)
            result[aLength + i] = b[i];
        result[aLength + bLength] = 0x79;
        return new AmlBuffer(result);
    }

    /// <summary>How many bytes of a resource template come before its end tag.</summary>
    private static int ResourceDataLength(byte[] template)
    {
        int i = 0;
        while (i < template.Length)
        {
            byte tag = template[i];
            if ((tag & 0x80) == 0)
            {
                if ((tag >> 3) == 0x0F) // end tag
                    return i;
                i += 1 + (tag & 7);
            }
            else
            {
                if (i + 2 >= template.Length)
                    break;
                i += 3 + (template[i + 1] | template[i + 2] << 8);
            }
        }
        return template.Length < i ? template.Length : i;
    }

    private AmlObject Mid(AmlObject source, ulong index, ulong length)
    {
        if (source is AmlString s)
        {
            if (index >= (ulong)s.Value.Length)
                return new AmlString("");
            ulong count = (ulong)s.Value.Length - index < length ? (ulong)s.Value.Length - index : length;
            return new AmlString(s.Value.Substring((int)index, (int)count));
        }
        byte[] bytes = ConvertToBuffer(source);
        if (index >= (ulong)bytes.Length)
            return new AmlBuffer(new byte[0]);
        int n = (int)((ulong)bytes.Length - index < length ? (ulong)bytes.Length - index : length);
        var result = new byte[n];
        for (int i = 0; i < n; i++)
            result[i] = bytes[(int)index + i];
        return new AmlBuffer(result);
    }

    /// <summary>A copy of a value, for storing (strings, buffers and packages are mutable); anything else is shared.</summary>
    private static AmlObject Copy(AmlObject value)
    {
        switch (value)
        {
            case AmlString s:
                return new AmlString(s.Value);
            case AmlBuffer b:
                return new AmlBuffer(CopyBytes(b.Data));
            case AmlPackage p:
            {
                var elements = new AmlObject[p.Elements.Length];
                for (int i = 0; i < elements.Length; i++)
                    elements[i] = Copy(p.Elements[i]);
                return new AmlPackage(elements);
            }
            default:
                return value;
        }
    }

    private static byte[] CopyBytes(byte[] bytes)
    {
        var copy = new byte[bytes.Length];
        for (int i = 0; i < bytes.Length; i++)
            copy[i] = bytes[i];
        return copy;
    }

    private static byte[] Join(byte[] a, byte[] b)
    {
        var result = new byte[a.Length + b.Length];
        for (int i = 0; i < a.Length; i++)
            result[i] = a[i];
        for (int i = 0; i < b.Length; i++)
            result[a.Length + i] = b[i];
        return result;
    }

    private static ulong FromBcd(ulong bcd)
    {
        ulong result = 0, scale = 1;
        for (; bcd != 0; bcd >>= 4, scale *= 10)
            result += (bcd & 0xF) * scale;
        return result;
    }

    private static ulong ToBcd(ulong value)
    {
        ulong result = 0;
        for (int shift = 0; value != 0 && shift < 64; shift += 4, value /= 10)
            result |= (value % 10) << shift;
        return result;
    }
}
