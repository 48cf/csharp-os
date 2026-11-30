namespace System;

/// <summary>
/// Formatting numbers as text, invariantly. Integers take the format strings "D" (decimal) and
/// "X" or "x" (hexadecimal, two's complement for negative numbers), each with an optional
/// minimum number of digits ("X8"); null or "" is "D".
/// </summary>
internal static unsafe class Number
{
    /// <summary>
    /// Formats an integer: negative tells its sign, magnitude its absolute value, and bits its
    /// two's complement in byteWidth bytes (for hexadecimal).
    /// </summary>
    public static string FormatInteger(bool negative, ulong magnitude, ulong bits, int byteWidth, string format)
    {
        char kind = 'D';
        int digits = 0;
        if (format != null && format.Length > 0)
        {
            kind = format[0];
            for (int i = 1; i < format.Length; i++)
            {
                char c = format[i];
                if (c < '0' || c > '9')
                    throw new FormatException("Format specifier was invalid.");
                digits = digits * 10 + (c - '0');
            }
        }

        char* buffer = stackalloc char[100];
        int start = 100;
        switch (kind)
        {
            case 'D' or 'd' or 'G' or 'g':
                do
                {
                    buffer[--start] = (char)('0' + magnitude % 10);
                    magnitude /= 10;
                } while (magnitude != 0);
                while (100 - start < digits && start > 1)
                    buffer[--start] = '0';
                if (negative)
                    buffer[--start] = '-';
                break;
            case 'X' or 'x':
                if (byteWidth < 8)
                    bits &= (1UL << (byteWidth * 8)) - 1;
                char letter = kind == 'X' ? 'A' : 'a';
                do
                {
                    int digit = (int)(bits & 0xF);
                    buffer[--start] = (char)(digit < 10 ? '0' + digit : letter + digit - 10);
                    bits >>= 4;
                } while (bits != 0);
                while (100 - start < digits && start > 0)
                    buffer[--start] = '0';
                break;
            default:
                throw new FormatException("Format specifier was invalid.");
        }
        return new string(buffer + start, 0, 100 - start);
    }

    public static string FormatSigned(long value, int byteWidth, string format) =>
        FormatInteger(value < 0, value < 0 ? (ulong)(-(value + 1)) + 1 : (ulong)value, (ulong)value, byteWidth, format);

    public static string FormatUnsigned(ulong value, int byteWidth, string format) => FormatInteger(false, value, value, byteWidth, format);

    /// <summary>
    /// Formats a floating-point number with up to significantDigits significant digits, in
    /// fixed-point notation, or scientific (1.5E+20) for very large and very small ones.
    /// (Approximate: .NET prints the shortest text that parses back to the same number.)
    /// </summary>
    public static string FormatFloat(double value, int significantDigits)
    {
        if (double.IsNaN(value))
            return "NaN";
        if (value == double.PositiveInfinity)
            return "∞";
        if (value == double.NegativeInfinity)
            return "-∞";

        char* buffer = stackalloc char[64];
        int length = 0;
        if (value < 0 || (value == 0 && 1 / value < 0))
        {
            buffer[length++] = '-';
            value = -value;
        }
        if (value == 0)
        {
            buffer[length++] = '0';
            return new string(buffer, 0, length);
        }

        // value = mantissa * 10^exponent, mantissa in [1, 10).
        int exponent = 0;
        while (value >= 10)
        {
            value /= 10;
            exponent++;
        }
        while (value < 1)
        {
            value *= 10;
            exponent--;
        }
        // The significant digits, rounded.
        ulong scaled = 1;
        for (int i = 1; i < significantDigits; i++)
            scaled *= 10;
        ulong digits = (ulong)(value * scaled + 0.5);
        if (digits >= scaled * 10)
        {
            digits /= 10;
            exponent++;
        }
        char* digitText = stackalloc char[20];
        int count = significantDigits;
        for (int i = count - 1; i >= 0; i--)
        {
            digitText[i] = (char)('0' + digits % 10);
            digits /= 10;
        }
        while (count > 1 && digitText[count - 1] == '0')
            count--;

        if (exponent >= -5 && exponent < significantDigits)
        {
            if (exponent < 0)
            {
                buffer[length++] = '0';
                buffer[length++] = '.';
                for (int i = -1; i > exponent; i--)
                    buffer[length++] = '0';
                for (int i = 0; i < count; i++)
                    buffer[length++] = digitText[i];
            }
            else
            {
                for (int i = 0; i <= exponent; i++)
                    buffer[length++] = i < count ? digitText[i] : '0';
                if (count > exponent + 1)
                {
                    buffer[length++] = '.';
                    for (int i = exponent + 1; i < count; i++)
                        buffer[length++] = digitText[i];
                }
            }
        }
        else
        {
            buffer[length++] = digitText[0];
            if (count > 1)
            {
                buffer[length++] = '.';
                for (int i = 1; i < count; i++)
                    buffer[length++] = digitText[i];
            }
            buffer[length++] = 'E';
            buffer[length++] = exponent < 0 ? '-' : '+';
            int magnitude = exponent < 0 ? -exponent : exponent;
            if (magnitude >= 100)
                buffer[length++] = (char)('0' + magnitude / 100);
            buffer[length++] = (char)('0' + magnitude / 10 % 10);
            buffer[length++] = (char)('0' + magnitude % 10);
        }
        return new string(buffer, 0, length);
    }
}
