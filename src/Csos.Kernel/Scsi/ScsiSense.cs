using System;

namespace Csos.Kernel.Scsi;

/// <summary>Sense keys: what kind of trouble a command ran into.</summary>
internal enum ScsiSenseKey : byte
{
    NoSense = 0x0,
    RecoveredError = 0x1,
    NotReady = 0x2,
    MediumError = 0x3,
    HardwareError = 0x4,
    IllegalRequest = 0x5,
    UnitAttention = 0x6,
    DataProtect = 0x7,
    BlankCheck = 0x8,
    AbortedCommand = 0xB,
    VolumeOverflow = 0xD,
    Miscompare = 0xE,
}

/// <summary>
/// Sense data: what a logical unit says about a command it ended with CHECK CONDITION. A key
/// (the kind of trouble), and the additional sense code and qualifier (exactly what).
/// </summary>
internal readonly struct ScsiSense(ScsiSenseKey key, byte code, byte qualifier)
{
    public ScsiSenseKey Key { get; } = key;
    public byte Code { get; } = code;
    public byte Qualifier { get; } = qualifier;

    /// <summary>Sense data in either format: fixed (response codes 0x70, 0x71) or descriptor (0x72, 0x73).</summary>
    public static ScsiSense Parse(byte[] data, int length)
    {
        if (length < 1)
            return default;
        byte responseCode = (byte)(data[0] & 0x7F);
        if (responseCode is 0x72 or 0x73)
            return length < 4 ? default : new ScsiSense((ScsiSenseKey)(data[1] & 0xF), data[2], data[3]);
        if (responseCode is 0x70 or 0x71 && length >= 3)
            return new ScsiSense((ScsiSenseKey)(data[2] & 0xF), length > 12 ? data[12] : (byte)0, length > 13 ? data[13] : (byte)0);
        return default;
    }

    /// <summary>Whether the command succeeded after all: there was nothing wrong, or the device dealt with it.</summary>
    public bool IsSuccess => Key is ScsiSenseKey.NoSense or ScsiSenseKey.RecoveredError;

    public override string ToString()
    {
        string key = Key switch
        {
            ScsiSenseKey.NoSense => "no sense",
            ScsiSenseKey.RecoveredError => "recovered error",
            ScsiSenseKey.NotReady => "not ready",
            ScsiSenseKey.MediumError => "medium error",
            ScsiSenseKey.HardwareError => "hardware error",
            ScsiSenseKey.IllegalRequest => "illegal request",
            ScsiSenseKey.UnitAttention => "unit attention",
            ScsiSenseKey.DataProtect => "data protect",
            ScsiSenseKey.BlankCheck => "blank check",
            ScsiSenseKey.AbortedCommand => "aborted command",
            ScsiSenseKey.VolumeOverflow => "volume overflow",
            ScsiSenseKey.Miscompare => "miscompare",
            _ => $"sense key 0x{(byte)Key:x}",
        };
        string what = (Code, Qualifier) switch
        {
            (0x00, 0x00) => "",
            (0x04, 0x01) => "becoming ready",
            (0x04, _) => "not ready",
            (0x11, _) => "unrecovered read error",
            (0x20, 0x00) => "invalid command operation code",
            (0x21, 0x00) => "logical block address out of range",
            (0x24, 0x00) => "invalid field in CDB",
            (0x25, 0x00) => "logical unit not supported",
            (0x27, _) => "write protected",
            (0x28, 0x00) => "medium may have changed",
            (0x29, _) => "power on or reset",
            (0x3A, _) => "medium not present",
            _ => $"ASC 0x{Code:x2}, ASCQ 0x{Qualifier:x2}",
        };
        return what.Length > 0 ? $"{key}: {what}" : key;
    }
}

/// <summary>A command failed: the logical unit said why (the sense), if it could.</summary>
internal sealed class ScsiException(string message, ScsiSense sense = default) : Exception(message)
{
    public ScsiSense Sense { get; } = sense;
}
