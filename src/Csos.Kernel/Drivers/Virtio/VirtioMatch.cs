using Csos.Kernel.Devices;

namespace Csos.Kernel.Drivers.Virtio;

/// <summary>Matches virtio devices of the type, over whichever transport reaches them (PCI, MMIO).</summary>
internal sealed class VirtioMatch(VirtioDeviceType type) : DeviceMatch
{
    public VirtioDeviceType Type { get; } = type;

    public override bool Accepts(Device device) => VirtioTransport.TypeOf(device) == Type;
}
