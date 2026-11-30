using System;

namespace Csos.Acpi;

/// <summary>AML's object types, numbered as ObjectType returns them.</summary>
public enum AmlType
{
    Uninitialized = 0,
    Integer = 1,
    String = 2,
    Buffer = 3,
    Package = 4,
    FieldUnit = 5,
    Device = 6,
    Event = 7,
    Method = 8,
    Mutex = 9,
    OperationRegion = 10,
    PowerResource = 11,
    Processor = 12,
    ThermalZone = 13,
    BufferField = 14,
    DdbHandle = 15,
    Debug = 16,
    /// <summary>Not an ObjectType number: a reference, from RefOf or Index.</summary>
    Reference = 100,
    /// <summary>Not an ObjectType number (it returns 0): a scope the namespace starts with, such as \_GPE.</summary>
    Scope = 101,
}

/// <summary>An AML object: a value (integer, string, buffer, package), or what a named object is (a device, a method, ...).</summary>
public abstract class AmlObject
{
    public abstract AmlType Type { get; }
}

public sealed class AmlInteger(ulong value) : AmlObject
{
    public ulong Value { get; } = value;
    public override AmlType Type => AmlType.Integer;
    public override string ToString() => $"0x{Value:x}";
}

/// <summary>An ASCII string. Mutable: Index can store a character into it.</summary>
public sealed class AmlString(string value) : AmlObject
{
    public string Value { get; set; } = value;
    public override AmlType Type => AmlType.String;
    public override string ToString() => "\"" + Value + "\"";
}

/// <summary>Bytes. Mutable: buffer fields and Index write into them.</summary>
public sealed class AmlBuffer(byte[] data) : AmlObject
{
    public byte[] Data { get; set; } = data;
    public override AmlType Type => AmlType.Buffer;

    public override string ToString()
    {
        var bytes = new string[Data.Length];
        for (int i = 0; i < bytes.Length; i++)
            bytes[i] = Data[i].ToString("x2");
        return "{" + string.Join(" ", bytes) + "}";
    }
}

/// <summary>
/// Objects in a list. An element is null if it's uninitialized (VarPackage's beyond those
/// given), or a reference to a named object (by name, maybe not resolved: see AmlReference).
/// </summary>
public sealed class AmlPackage(AmlObject[] elements) : AmlObject
{
    public AmlObject[] Elements { get; } = elements;
    public override AmlType Type => AmlType.Package;

    public override string ToString()
    {
        var items = new string[Elements.Length];
        for (int i = 0; i < items.Length; i++)
            items[i] = Elements[i]?.ToString() ?? "uninitialized";
        return "Package {" + string.Join(", ", items) + "}";
    }
}

/// <summary>A control method: AML code, or (for _OSI) a native one.</summary>
public sealed class AmlMethod : AmlObject
{
    internal AmlMethod(int argCount, bool serialized, int syncLevel, byte[] code, int start, int end)
    {
        ArgCount = argCount;
        Serialized = serialized;
        SyncLevel = syncLevel;
        Code = code;
        Start = start;
        End = end;
    }

    internal AmlMethod(int argCount, Func<AmlObject[], AmlObject> native)
    {
        ArgCount = argCount;
        Native = native;
    }

    public int ArgCount { get; }
    public bool Serialized { get; }
    public int SyncLevel { get; }
    internal byte[] Code { get; }
    internal int Start { get; }
    internal int End { get; }
    internal Func<AmlObject[], AmlObject> Native { get; }
    public override AmlType Type => AmlType.Method;
    public override string ToString() => $"Method ({ArgCount} args)";
}

public sealed class AmlDevice : AmlObject
{
    public override AmlType Type => AmlType.Device;
    public override string ToString() => "Device";
}

/// <summary>A scope the namespace starts with (\_GPE, \_PR, \_TZ, \_SI), and the root.</summary>
public sealed class AmlScope : AmlObject
{
    public override AmlType Type => AmlType.Scope;
    public override string ToString() => "Scope";
}

public sealed class AmlProcessor(byte id, uint blockAddress, byte blockLength) : AmlObject
{
    public byte Id { get; } = id;
    public uint BlockAddress { get; } = blockAddress;
    public byte BlockLength { get; } = blockLength;
    public override AmlType Type => AmlType.Processor;
    public override string ToString() => $"Processor {Id}";
}

public sealed class AmlPowerResource(byte systemLevel, ushort resourceOrder) : AmlObject
{
    public byte SystemLevel { get; } = systemLevel;
    public ushort ResourceOrder { get; } = resourceOrder;
    public override AmlType Type => AmlType.PowerResource;
    public override string ToString() => "PowerResource";
}

public sealed class AmlThermalZone : AmlObject
{
    public override AmlType Type => AmlType.ThermalZone;
    public override string ToString() => "ThermalZone";
}

/// <summary>A mutex. There's one thread, so acquiring always succeeds: it only counts.</summary>
public sealed class AmlMutex(int syncLevel) : AmlObject
{
    public int SyncLevel { get; } = syncLevel;
    internal int Depth { get; set; }
    public override AmlType Type => AmlType.Mutex;
    public override string ToString() => "Mutex";
}

public sealed class AmlEvent : AmlObject
{
    internal ulong Count { get; set; }
    public override AmlType Type => AmlType.Event;
    public override string ToString() => "Event";
}

/// <summary>Address spaces an operation region can be in.</summary>
public enum RegionSpace : byte
{
    SystemMemory = 0,
    SystemIO = 1,
    PciConfig = 2,
    EmbeddedControl = 3,
    SMBus = 4,
    SystemCmos = 5,
    PciBarTarget = 6,
    Ipmi = 7,
    GeneralPurposeIO = 8,
    GenericSerialBus = 9,
    Pcc = 10,
}

/// <summary>A range of an address space that fields are laid over.</summary>
public sealed class AmlOperationRegion(RegionSpace space, ulong offset, ulong length, AcpiNode node) : AmlObject
{
    public RegionSpace Space { get; } = space;
    public ulong Offset { get; } = offset;
    public ulong Length { get; } = length;
    /// <summary>Its node: a PCI_Config region's device is the one it's declared in.</summary>
    public AcpiNode Node { get; } = node;
    // A PCI_Config region's function, found the first time it's accessed.
    internal bool PciAddressKnown { get; set; }
    internal PciLocation PciAddress { get; set; }
    public override AmlType Type => AmlType.OperationRegion;
    public override string ToString() => $"OperationRegion ({Space}, 0x{Offset:x}, 0x{Length:x})";
}

internal enum FieldKind { Region, Index, Bank }

/// <summary>
/// Bits of an operation region: a Field's, or an IndexField's (whose data is reached by writing
/// its offset to one field and accessing another), or a BankField's (whose region is selected
/// by writing a value to another field first).
/// </summary>
public sealed class AmlFieldUnit : AmlObject
{
    internal FieldKind Kind { get; init; }
    internal AmlOperationRegion Region { get; init; }
    internal AmlFieldUnit IndexRegister { get; init; }
    internal AmlFieldUnit DataRegister { get; init; }
    internal AmlFieldUnit BankRegister { get; init; }
    internal ulong BankValue { get; init; }
    internal ulong BitOffset { get; init; }
    internal ulong BitLength { get; init; }
    /// <summary>The field flags: access type (bits 0-3), lock (4), update rule (5-6).</summary>
    internal byte Flags { get; init; }
    public override AmlType Type => AmlType.FieldUnit;
    public override string ToString() => $"FieldUnit (bit 0x{BitOffset:x}, {BitLength} bits)";
}

/// <summary>Bits of a buffer, from CreateField and friends.</summary>
public sealed class AmlBufferField(AmlBuffer buffer, ulong bitOffset, ulong bitLength) : AmlObject
{
    internal AmlBuffer Buffer { get; } = buffer;
    internal ulong BitOffset { get; } = bitOffset;
    internal ulong BitLength { get; } = bitLength;
    public override AmlType Type => AmlType.BufferField;
    public override string ToString() => $"BufferField (bit 0x{BitOffset:x}, {BitLength} bits)";
}

internal enum ReferenceKind
{
    /// <summary>A named object (from RefOf, or a name in a package, which may not resolve yet).</summary>
    Name,
    /// <summary>A method's local or argument (RefOf (Local0)).</summary>
    Slot,
    /// <summary>An element of a package, or a byte of a buffer or a character of a string (Index).</summary>
    Index,
}

/// <summary>A reference, from RefOf, CondRefOf or Index; or a name in a package.</summary>
public sealed class AmlReference : AmlObject
{
    internal ReferenceKind Kind { get; init; }
    // Name: the node, or (unresolved) the name and the scope to look it up from.
    internal AcpiNode Node { get; init; }
    internal AmlName Name { get; init; }
    internal AcpiNode Scope { get; init; }
    // Slot: the frame's locals or arguments, and which.
    internal AmlObject[] Slots { get; init; }
    // Index: the package, buffer or string, and which element.
    internal AmlObject Container { get; init; }
    internal int Index { get; init; }

    public override AmlType Type => AmlType.Reference;

    /// <summary>The named object it refers to, if it's a reference to one (null if the name doesn't resolve).</summary>
    public AcpiNode Target => Kind != ReferenceKind.Name ? null : Node ?? AcpiNamespace.Resolve(Scope, Name);

    public override string ToString() => Kind switch
    {
        ReferenceKind.Name => Target?.Path ?? Name.ToString(),
        ReferenceKind.Slot => "RefOf (local or argument)",
        _ => $"Index ({Container.Type}, {Index})",
    };
}

/// <summary>A PCI function's address, for PCI_Config regions.</summary>
public readonly struct PciLocation(ushort segment, byte bus, byte device, byte function)
{
    public ushort Segment { get; } = segment;
    public byte Bus { get; } = bus;
    public byte Device { get; } = device;
    public byte Function { get; } = function;
    public override string ToString() => $"{Segment:x4}:{Bus:x2}:{Device:x2}.{Function:x}";
}
