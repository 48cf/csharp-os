namespace Csos.Kernel.Devices;

/// <summary>
/// A kind of device a driver drives, by what identifies it: an ACPI ID, a PCI class, a virtio
/// device type... The device tree offers a driver each device one of its matches accepts.
/// </summary>
internal abstract class DeviceMatch
{
    /// <summary>Whether the device is of the kind. It only looks: nothing may be touched yet.</summary>
    public abstract bool Accepts(Device device);
}

/// <summary>A match only devices of one type (PciFunction, say) can meet.</summary>
internal abstract class DeviceMatch<TDevice> : DeviceMatch where TDevice : Device
{
    public sealed override bool Accepts(Device device) => device is TDevice typed && Accepts(typed);

    protected abstract bool Accepts(TDevice device);
}
