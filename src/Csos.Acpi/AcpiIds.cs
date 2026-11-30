namespace Csos.Acpi;

/// <summary>Device IDs (_HID, _CID), which are strings ("ACPI0003"), or EISA IDs compressed into integers ("PNP0A03").</summary>
public static class AcpiIds
{
    /// <summary>The ID as text: a string as it is, an integer decoded as an EISA ID; null for anything else.</summary>
    public static string Text(AmlObject id) => id switch
    {
        AmlString s => s.Value,
        AmlInteger i => DecodeEisaId((uint)i.Value),
        _ => null,
    };

    /// <summary>
    /// An EISA ID's text: three letters of five bits each, and four hexadecimal digits, in the
    /// integer's bytes in big-endian order (EisaId ("PNP0A03") is 0x030AD041).
    /// </summary>
    public static string DecodeEisaId(uint value)
    {
        uint id = (value & 0xFF) << 24 | (value >> 8 & 0xFF) << 16 | (value >> 16 & 0xFF) << 8 | value >> 24;
        var chars = new char[7];
        chars[0] = (char)('@' + (id >> 26 & 0x1F));
        chars[1] = (char)('@' + (id >> 21 & 0x1F));
        chars[2] = (char)('@' + (id >> 16 & 0x1F));
        const string hex = "0123456789ABCDEF";
        for (int i = 0; i < 4; i++)
            chars[3 + i] = hex[(int)(id >> (12 - 4 * i) & 0xF)];
        return new string(chars);
    }
}
