using System.Collections.Generic;
using Csos.Kernel.Devices;
using Csos.Kernel.Interrupts;

namespace Csos.Kernel.Pci;

/// <summary>Where a PCI function is: segment, bus, device (0 to 31) and function (0 to 7).</summary>
internal readonly struct PciAddress(ushort segment, byte bus, byte device, byte function)
{
    public ushort Segment { get; } = segment;
    public byte Bus { get; } = bus;
    public byte Device { get; } = device;
    public byte Function { get; } = function;

    /// <summary>"0000:00:1f.2"</summary>
    public override string ToString() => $"{Segment:x4}:{Bus:x2}:{Device:x2}.{Function:x}";
}

/// <summary>A capability in a function's configuration space: its ID, and where it is.</summary>
internal readonly struct PciCapability(ushort id, ushort offset, bool extended)
{
    public ushort Id { get; } = id;
    public ushort Offset { get; } = offset;
    /// <summary>A PCI Express extended capability (past the first 256 bytes), whose IDs are their own.</summary>
    public bool Extended { get; } = extended;
}

/// <summary>
/// A PCI function: what PCI enumerates, and drivers drive. Its configuration space is
/// memory-mapped (ECAM). Its BARs are sized when it's found, so its resources are what it
/// decodes, where the firmware put it.
/// </summary>
internal sealed unsafe class PciFunction : Device
{
    // Configuration space registers.
    public const int VendorIdRegister = 0x00, DeviceIdRegister = 0x02, CommandRegister = 0x04, StatusRegister = 0x06;
    public const int RevisionRegister = 0x08, HeaderTypeRegister = 0x0E, FirstBarRegister = 0x10;
    public const int SecondaryBusRegister = 0x19, SubordinateBusRegister = 0x1A;
    public const int CapabilitiesPointerRegister = 0x34, InterruptPinRegister = 0x3D;

    // Command register bits.
    public const ushort IoSpaceEnable = 1 << 0, MemorySpaceEnable = 1 << 1, BusMasterEnable = 1 << 2, InterruptDisable = 1 << 10;

    // Capability IDs.
    public const ushort PciExpressCapability = 0x10;

    private readonly byte* _config;
    private readonly DeviceResource[] _bars = new DeviceResource[6];
    private readonly List<PciCapability> _capabilities = new();

    internal PciFunction(PciAddress address, byte* config)
    {
        Address = address;
        _config = config;
        VendorId = Read16(VendorIdRegister);
        DeviceId = Read16(DeviceIdRegister);
        uint classAndRevision = Read32(RevisionRegister);
        Revision = (byte)classAndRevision;
        ProgrammingInterface = (byte)(classAndRevision >> 8);
        Subclass = (byte)(classAndRevision >> 16);
        Class = (byte)(classAndRevision >> 24);
        HeaderType = (byte)(Read8(HeaderTypeRegister) & 0x7F);
        IsMultiFunction = (Read8(HeaderTypeRegister) & 0x80) != 0;
        InterruptPin = HeaderType <= 1 ? Read8(InterruptPinRegister) : (byte)0;
        if (IsBridge)
        {
            SecondaryBus = Read8(SecondaryBusRegister);
            SubordinateBus = Read8(SubordinateBusRegister);
        }
        SizeBars();
        FindCapabilities();
    }

    public PciAddress Address { get; }
    public ushort VendorId { get; }
    public ushort DeviceId { get; }
    public byte Class { get; }
    public byte Subclass { get; }
    public byte ProgrammingInterface { get; }
    public byte Revision { get; }
    /// <summary>0: an endpoint; 1: a PCI-to-PCI bridge; 2: a CardBus bridge.</summary>
    public byte HeaderType { get; }
    /// <summary>Of function 0: whether the device has functions other than 0.</summary>
    public bool IsMultiFunction { get; }
    /// <summary>The legacy interrupt pin it uses: 1 to 4 for INTA# to INTD#; 0 for none.</summary>
    public byte InterruptPin { get; }
    public bool IsBridge => HeaderType == 1;
    /// <summary>Of a bridge: the bus behind it, and the highest bus number below that.</summary>
    public byte SecondaryBus { get; }
    public byte SubordinateBus { get; }

    public IReadOnlyList<PciCapability> Capabilities => _capabilities;

    /// <summary>Where its interrupt pin (INTx) is routed, also among its resources; null if it has no pin, or it couldn't be routed.</summary>
    public IrqResource LegacyInterrupt { get; internal set; }

    public override string Name => $"{Address.Bus:x2}:{Address.Device:x2}.{Address.Function:x}";

    public override string Description
    {
        get
        {
            string text = $"{VendorId:x4}:{DeviceId:x4} {PciClasses.Name(Class, Subclass, ProgrammingInterface)}";
            if (IsBridge)
                text += $", buses {SecondaryBus:x2}-{SubordinateBus:x2}";
            if (InterruptPin is >= 1 and <= 4)
                text += $", INT{(char)('A' + InterruptPin - 1)}#";
            if (_capabilities.Count > 0)
            {
                // A run of the same capability (virtio's vendor-specific ones) as one name and a count.
                var names = new List<string>();
                for (int i = 0; i < _capabilities.Count;)
                {
                    string name = PciClasses.CapabilityName(_capabilities[i]);
                    int run = 1;
                    while (i + run < _capabilities.Count && PciClasses.CapabilityName(_capabilities[i + run]) == name)
                        run++;
                    names.Add(run == 1 ? name : $"{name}x{run}");
                    i += run;
                }
                text += ", " + string.Join(" ", names.ToArray());
            }
            if (AcpiCompanion != null)
                text += $", ACPI {AcpiCompanion.Path}";
            return text;
        }
    }

    /// <summary>What the BAR decodes (a MemoryResource or an IoPortResource); null if it's not implemented, or the upper half of a 64-bit BAR.</summary>
    public DeviceResource Bar(int index) => _bars[index];

    /// <summary>Where the capability with the ID is (the first, if there are several); 0 if it has none.</summary>
    public int FindCapability(ushort id, bool extended = false)
    {
        foreach (var capability in _capabilities)
        {
            if (capability.Id == id && capability.Extended == extended)
                return capability.Offset;
        }
        return 0;
    }

    public ushort Command
    {
        get => Read16(CommandRegister);
        set => Write16(CommandRegister, value);
    }

    public byte Read8(int offset) => ConfigSpace.Read8(_config, offset);
    public ushort Read16(int offset) => ConfigSpace.Read16(_config, offset);
    public uint Read32(int offset) => ConfigSpace.Read32(_config, offset);
    public void Write8(int offset, byte value) => ConfigSpace.Write8(_config, offset, value);
    public void Write16(int offset, ushort value) => ConfigSpace.Write16(_config, offset, value);
    public void Write32(int offset, uint value) => ConfigSpace.Write32(_config, offset, value);

    /// <summary>
    /// Finds what each BAR decodes: writing all ones to it, the address bits that stay zero
    /// give its size. Decoding is off meanwhile (but for host bridges, which may decode
    /// memory everything needs), so the device doesn't answer at the bogus address; and
    /// interrupts are, so no handler runs while it doesn't answer at its own.
    /// </summary>
    private void SizeBars()
    {
        int count = HeaderType switch { 0 => 6, 1 => 2, _ => 0 };
        if (count == 0)
            return;
        using var _ = InterruptState.Disable();
        ushort command = Command;
        if (Class != 0x06 || Subclass != 0x00)
            Command = (ushort)(command & ~(IoSpaceEnable | MemorySpaceEnable));
        for (int i = 0; i < count; i++)
        {
            int register = FirstBarRegister + i * 4;
            uint low = Read32(register);
            if ((low & 1) != 0)
            {
                uint mask = Probe(register, low) & ~3u;
                if (mask == 0)
                    continue;
                // The upper 16 bits may not be implemented (reading as zero): I/O addresses are 16 bits.
                ushort size = (ushort)(~(mask | 0xFFFF_0000) + 1);
                _bars[i] = new IoPortResource((ushort)(low & ~3u), size);
                AddResource(_bars[i]);
            }
            else
            {
                bool is64 = ((low >> 1) & 3) == 2 && i + 1 < count;
                bool prefetchable = (low & 8) != 0;
                ulong address = low & ~0xFu;
                ulong mask = Probe(register, low) & ~0xFu;
                if (is64)
                {
                    uint high = Read32(register + 4);
                    address |= (ulong)high << 32;
                    mask |= (ulong)Probe(register + 4, high) << 32;
                }
                // Not implemented: no address bit sticks.
                bool implemented = mask != 0;
                if (!is64)
                    mask |= 0xFFFF_FFFF_0000_0000;
                if (implemented)
                {
                    _bars[i] = new MemoryResource(address, ~mask + 1, prefetchable);
                    AddResource(_bars[i]);
                }
                if (is64)
                    i++;
            }
        }
        Command = command;
    }

    /// <summary>Writes all ones to the BAR register, and returns what it reads back as, putting back what it held.</summary>
    private uint Probe(int register, uint value)
    {
        Write32(register, 0xFFFF_FFFF);
        uint mask = Read32(register);
        Write32(register, value);
        return mask;
    }

    /// <summary>Walks the capability list, and PCI Express's extended one if it's a PCI Express function.</summary>
    private void FindCapabilities()
    {
        if (HeaderType > 1 || (Read16(StatusRegister) & (1 << 4)) == 0)
            return;
        int offset = Read8(CapabilitiesPointerRegister) & ~3;
        // At most 48 capabilities fit: a bound in case the list loops.
        for (int n = 0; offset >= 0x40 && n < 48; n++)
        {
            _capabilities.Add(new PciCapability(Read8(offset), (ushort)offset, extended: false));
            offset = Read8(offset + 1) & ~3;
        }
        if (FindCapability(PciExpressCapability) == 0)
            return;
        offset = 0x100;
        for (int n = 0; offset >= 0x100 && n < 960; n++)
        {
            uint header = Read32(offset);
            if (header == 0 || header == 0xFFFF_FFFF)
                break;
            _capabilities.Add(new PciCapability((ushort)header, (ushort)offset, extended: true));
            offset = (int)(header >> 20) & ~3;
        }
    }
}
