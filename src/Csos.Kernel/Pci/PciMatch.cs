using Csos.Kernel.Devices;

namespace Csos.Kernel.Pci;

/// <summary>
/// Matches PCI functions of a class (and maybe subclass and programming interface), or of one
/// vendor's device. Each part left out matches anything.
/// </summary>
internal sealed class PciMatch : DeviceMatch<PciFunction>
{
    private readonly int _vendorId, _deviceId, _class, _subclass, _programmingInterface;

    private PciMatch(int vendorId, int deviceId, int @class, int subclass, int programmingInterface)
    {
        _vendorId = vendorId;
        _deviceId = deviceId;
        _class = @class;
        _subclass = subclass;
        _programmingInterface = programmingInterface;
    }

    /// <summary>Functions of the class, and of the subclass and programming interface if they're given.</summary>
    public static PciMatch Class(byte @class, int subclass = -1, int programmingInterface = -1) =>
        new(-1, -1, @class, subclass, programmingInterface);

    /// <summary>Functions that are the vendor's device.</summary>
    public static PciMatch Device(ushort vendorId, ushort deviceId) => new(vendorId, deviceId, -1, -1, -1);

    protected override bool Accepts(PciFunction function) =>
        (_vendorId < 0 || _vendorId == function.VendorId) &&
        (_deviceId < 0 || _deviceId == function.DeviceId) &&
        (_class < 0 || _class == function.Class) &&
        (_subclass < 0 || _subclass == function.Subclass) &&
        (_programmingInterface < 0 || _programmingInterface == function.ProgrammingInterface);
}
