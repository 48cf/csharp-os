using System;

namespace Csos.Runtime;

/// <summary>
/// Reading DWARF's encodings, as .eh_frame, .eh_frame_hdr and LSDAs use them: LEB128 numbers,
/// and pointers in a DW_EH_PE_* encoding. Values are read a byte at a time, since they aren't
/// aligned.
/// </summary>
public static unsafe class Dwarf
{
    // DW_EH_PE_*: how a value is encoded. The low four bits are its format...
    public const byte AbsolutePointer = 0x00;
    public const byte ULeb128 = 0x01;
    public const byte UData2 = 0x02;
    public const byte UData4 = 0x03;
    public const byte UData8 = 0x04;
    public const byte SLeb128 = 0x09;
    public const byte SData2 = 0x0A;
    public const byte SData4 = 0x0B;
    public const byte SData8 = 0x0C;
    // ... the next three what it's relative to ...
    public const byte PCRelative = 0x10;
    public const byte DataRelative = 0x30;
    // ... and the top one whether it's the address of the value rather than the value.
    public const byte Indirect = 0x80;
    /// <summary>No value at all.</summary>
    public const byte Omit = 0xFF;

    /// <summary>
    /// A pointer. Zero stays zero (no pointer); otherwise it's relative to where it's stored, or
    /// to dataBase, if so encoded, and loaded through, if indirect.
    /// </summary>
    public static nuint ReadEncoded(byte** p, byte encoding, nuint dataBase)
    {
        if (encoding == Omit)
            return 0;
        byte* at = *p;
        nuint value = ReadValue(p, encoding);
        if (value == 0)
            return 0;
        switch (encoding & 0x70)
        {
            case 0:
                break;
            case PCRelative:
                value += (nuint)at;
                break;
            case DataRelative:
                value += dataBase;
                break;
            default:
                Environment.FailFast("a DWARF pointer encoding csos doesn't know");
                break;
        }
        if ((encoding & Indirect) != 0)
            value = *(nuint*)value;
        return value;
    }

    /// <summary>A value in the encoding's format (its low four bits).</summary>
    public static nuint ReadValue(byte** p, byte encoding)
    {
        switch (encoding & 0x0F)
        {
            case AbsolutePointer: return (nuint)ReadBytes(p, sizeof(nuint));
            case ULeb128: return ReadULeb128(p);
            case UData2: return (nuint)ReadBytes(p, 2);
            case UData4: return (nuint)ReadBytes(p, 4);
            case UData8: return (nuint)ReadBytes(p, 8);
            case SLeb128: return (nuint)ReadSLeb128(p);
            case SData2: return (nuint)(nint)(short)ReadBytes(p, 2);
            case SData4: return (nuint)(nint)(int)ReadBytes(p, 4);
            case SData8: return (nuint)ReadBytes(p, 8);
            default:
                Environment.FailFast("a DWARF value format csos doesn't know");
                return 0;
        }
    }

    /// <summary>How many bytes a value in the encoding's format takes (for the fixed-size ones).</summary>
    public static int Size(byte encoding)
    {
        switch (encoding & 0x0F)
        {
            case UData2: case SData2: return 2;
            case UData4: case SData4: return 4;
            default: return 8; // AbsolutePointer, UData8, SData8
        }
    }

    /// <summary>A little-endian unsigned value of count bytes.</summary>
    public static ulong ReadBytes(byte** p, int count)
    {
        ulong value = 0;
        for (int i = 0; i < count; i++)
            value |= (ulong)(*p)[i] << (8 * i);
        *p += count;
        return value;
    }

    public static nuint ReadULeb128(byte** p)
    {
        nuint value = 0;
        int shift = 0;
        byte b;
        do
        {
            b = *(*p)++;
            value |= (nuint)(b & 0x7F) << shift;
            shift += 7;
        } while ((b & 0x80) != 0);
        return value;
    }

    public static nint ReadSLeb128(byte** p)
    {
        nint value = 0;
        int shift = 0;
        byte b;
        do
        {
            b = *(*p)++;
            value |= (nint)(b & 0x7F) << shift;
            shift += 7;
        } while ((b & 0x80) != 0);
        if (shift < 8 * sizeof(nint) && (b & 0x40) != 0)
            value |= -((nint)1 << shift);
        return value;
    }
}
