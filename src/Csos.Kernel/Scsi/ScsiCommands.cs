using Csos.Kernel.Memory;

namespace Csos.Kernel.Scsi;

/// <summary>Which way a command's data goes: none, from the device (IN), or to it (OUT).</summary>
internal enum ScsiDirection
{
    None,
    In,
    Out,
}

/// <summary>
/// A command for a logical unit: its command descriptor block (the operation code and its
/// fields, big-endian), and its data: the memory Data describes, which the device fills (IN) or
/// reads (OUT), directly.
/// </summary>
internal sealed class ScsiRequest
{
    public ScsiRequest(byte[] cdb, ScsiDirection direction = ScsiDirection.None, ScatterGatherList data = null)
    {
        Cdb = cdb;
        Direction = data == null || data.Length == 0 ? ScsiDirection.None : direction;
        Data = Direction == ScsiDirection.None ? null : data;
    }

    public byte[] Cdb { get; }
    public ScsiDirection Direction { get; }
    public ScatterGatherList Data { get; }

    /// <summary>How many bytes of data it moves, at most.</summary>
    public int Length => Data == null ? 0 : (int)Data.Length;

    public byte OperationCode => Cdb[0];

    public override string ToString() => ScsiCommands.Name(OperationCode);
}

/// <summary>What a logical unit said about a command: its status, and how many bytes of data moved.</summary>
internal readonly struct ScsiResult(byte status, int transferred)
{
    public const byte Good = 0x00, CheckCondition = 0x02, Busy = 0x08, ReservationConflict = 0x18, TaskSetFull = 0x28;

    public byte Status { get; } = status;
    public int Transferred { get; } = transferred;
}

/// <summary>The SCSI commands (SPC and SBC's) the stack uses: their command descriptor blocks.</summary>
internal static class ScsiCommands
{
    public const byte TestUnitReadyCode = 0x00, RequestSenseCode = 0x03, InquiryCode = 0x12, ModeSense6Code = 0x1A;
    public const byte StartStopUnitCode = 0x1B, ReadCapacity10Code = 0x25, Read10Code = 0x28, Write10Code = 0x2A;
    public const byte SynchronizeCache10Code = 0x35, Read16Code = 0x88, Write16Code = 0x8A, ServiceActionIn16Code = 0x9E;
    private const byte ReadCapacity16Action = 0x10;

    /// <summary>INQUIRY's standard data: at least 36 bytes, which is all that's asked for.</summary>
    public const int InquiryLength = 36;
    public const int SenseLength = 18;
    public const int ReadCapacity10Length = 8, ReadCapacity16Length = 32;
    public const int ModeSenseLength = 192;

    public static byte[] TestUnitReady() => new byte[6];

    public static byte[] RequestSense() => [RequestSenseCode, 0, 0, 0, SenseLength, 0];

    public static byte[] Inquiry() => [InquiryCode, 0, 0, 0, InquiryLength, 0];

    /// <summary>MODE SENSE (6) of every page (0x3F), its current values: the header says whether the medium's write-protected.</summary>
    public static byte[] ModeSense6() => [ModeSense6Code, 0, 0x3F, 0, ModeSenseLength, 0];

    public static byte[] ReadCapacity10() => [ReadCapacity10Code, 0, 0, 0, 0, 0, 0, 0, 0, 0];

    public static byte[] ReadCapacity16()
    {
        var cdb = new byte[16];
        cdb[0] = ServiceActionIn16Code;
        cdb[1] = ReadCapacity16Action;
        PutBigEndian32(cdb, 10, ReadCapacity16Length);
        return cdb;
    }

    /// <summary>READ or WRITE of count blocks from the block: the 10-byte command if the block and count fit, the 16-byte one if not.</summary>
    public static byte[] ReadWrite(bool write, ulong block, uint count)
    {
        if (block + count <= 0x1_0000_0000 && count <= 0xFFFF)
        {
            var cdb = new byte[10];
            cdb[0] = write ? Write10Code : Read10Code;
            PutBigEndian32(cdb, 2, (uint)block);
            cdb[7] = (byte)(count >> 8);
            cdb[8] = (byte)count;
            return cdb;
        }
        var long16 = new byte[16];
        long16[0] = write ? Write16Code : Read16Code;
        PutBigEndian32(long16, 2, (uint)(block >> 32));
        PutBigEndian32(long16, 6, (uint)block);
        PutBigEndian32(long16, 10, count);
        return long16;
    }

    /// <summary>SYNCHRONIZE CACHE (10) of every block: what's been written reaches the medium.</summary>
    public static byte[] SynchronizeCache10() => [SynchronizeCache10Code, 0, 0, 0, 0, 0, 0, 0, 0, 0];

    public static uint ReadBigEndian32(byte[] bytes, int offset) =>
        (uint)(bytes[offset] << 24 | bytes[offset + 1] << 16 | bytes[offset + 2] << 8 | bytes[offset + 3]);

    public static ulong ReadBigEndian64(byte[] bytes, int offset) =>
        (ulong)ReadBigEndian32(bytes, offset) << 32 | ReadBigEndian32(bytes, offset + 4);

    private static void PutBigEndian32(byte[] bytes, int offset, uint value)
    {
        bytes[offset] = (byte)(value >> 24);
        bytes[offset + 1] = (byte)(value >> 16);
        bytes[offset + 2] = (byte)(value >> 8);
        bytes[offset + 3] = (byte)value;
    }

    public static string Name(byte operationCode) => operationCode switch
    {
        TestUnitReadyCode => "TEST UNIT READY",
        RequestSenseCode => "REQUEST SENSE",
        InquiryCode => "INQUIRY",
        ModeSense6Code => "MODE SENSE (6)",
        StartStopUnitCode => "START STOP UNIT",
        ReadCapacity10Code => "READ CAPACITY (10)",
        Read10Code => "READ (10)",
        Write10Code => "WRITE (10)",
        SynchronizeCache10Code => "SYNCHRONIZE CACHE (10)",
        Read16Code => "READ (16)",
        Write16Code => "WRITE (16)",
        ServiceActionIn16Code => "SERVICE ACTION IN (16)",
        _ => $"command 0x{operationCode:x2}",
    };

    /// <summary>What a peripheral device type is, for people.</summary>
    public static string PeripheralTypeName(byte type) => type switch
    {
        0x00 => "direct-access",
        0x01 => "sequential-access",
        0x04 => "write-once",
        0x05 => "CD/DVD",
        0x07 => "optical memory",
        0x0C => "storage array controller",
        0x0D => "enclosure services",
        0x0E => "simplified direct-access",
        _ => $"peripheral type 0x{type:x2}",
    };
}
