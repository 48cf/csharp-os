namespace Csos.Acpi;

/// <summary>AML's opcodes. The extended ones follow the prefix byte 0x5B (ExtOp).</summary>
internal static class Op
{
    public const byte Zero = 0x00, One = 0x01, Alias = 0x06, Name = 0x08;
    public const byte BytePrefix = 0x0A, WordPrefix = 0x0B, DWordPrefix = 0x0C, StringPrefix = 0x0D, QWordPrefix = 0x0E;
    public const byte Scope = 0x10, Buffer = 0x11, Package = 0x12, VarPackage = 0x13, Method = 0x14, External = 0x15;
    public const byte DualNamePrefix = 0x2E, MultiNamePrefix = 0x2F;
    public const byte ExtPrefix = 0x5B, RootChar = 0x5C, ParentPrefix = 0x5E;
    public const byte Local0 = 0x60, Local7 = 0x67, Arg0 = 0x68, Arg6 = 0x6E;
    public const byte Store = 0x70, RefOf = 0x71, Add = 0x72, Concat = 0x73, Subtract = 0x74, Increment = 0x75, Decrement = 0x76;
    public const byte Multiply = 0x77, Divide = 0x78, ShiftLeft = 0x79, ShiftRight = 0x7A, And = 0x7B, NAnd = 0x7C, Or = 0x7D;
    public const byte NOr = 0x7E, XOr = 0x7F, Not = 0x80, FindSetLeftBit = 0x81, FindSetRightBit = 0x82, DerefOf = 0x83;
    public const byte ConcatRes = 0x84, Mod = 0x85, Notify = 0x86, SizeOf = 0x87, Index = 0x88, Match = 0x89;
    public const byte CreateDWordField = 0x8A, CreateWordField = 0x8B, CreateByteField = 0x8C, CreateBitField = 0x8D;
    public const byte ObjectType = 0x8E, CreateQWordField = 0x8F;
    public const byte LAnd = 0x90, LOr = 0x91, LNot = 0x92, LEqual = 0x93, LGreater = 0x94, LLess = 0x95;
    public const byte ToBuffer = 0x96, ToDecimalString = 0x97, ToHexString = 0x98, ToInteger = 0x99, ToStringOp = 0x9C;
    public const byte CopyObject = 0x9D, Mid = 0x9E, Continue = 0x9F;
    public const byte If = 0xA0, Else = 0xA1, While = 0xA2, Noop = 0xA3, Return = 0xA4, Break = 0xA5;
    public const byte BreakPoint = 0xCC, Ones = 0xFF;

    // After ExtPrefix.
    public const byte Mutex = 0x01, Event = 0x02, CondRefOf = 0x12, CreateField = 0x13, LoadTable = 0x1F, Load = 0x20;
    public const byte Stall = 0x21, Sleep = 0x22, Acquire = 0x23, Signal = 0x24, Wait = 0x25, Reset = 0x26, Release = 0x27;
    public const byte FromBcd = 0x28, ToBcd = 0x29, Unload = 0x2A, Revision = 0x30, Debug = 0x31, Fatal = 0x32, Timer = 0x33;
    public const byte OpRegion = 0x80, Field = 0x81, Device = 0x82, Processor = 0x83, PowerRes = 0x84, ThermalZone = 0x85;
    public const byte IndexField = 0x86, BankField = 0x87, DataRegion = 0x88;
}
