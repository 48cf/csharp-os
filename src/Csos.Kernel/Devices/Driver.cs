using System.Threading.Tasks;

namespace Csos.Kernel.Devices;

/// <summary>
/// Drives some kind of device. <see cref="DeviceTree"/> offers it each device without a driver
/// that one of its <see cref="Matches"/> accepts; the first driver offered a device starts it,
/// on the event loop.
/// </summary>
internal abstract class Driver
{
    public abstract string Name { get; }

    /// <summary>What it drives.</summary>
    public abstract DeviceMatch[] Matches { get; }

    /// <summary>Whether one of its matches accepts the device. It only looks: nothing may be touched yet.</summary>
    public virtual bool Accepts(Device device)
    {
        foreach (var match in Matches)
        {
            if (match.Accepts(device))
                return true;
        }
        return false;
    }

    /// <summary>
    /// Takes the device over. The device is started when the task completes, or failed if it
    /// throws (and its driver should have left it alone): as it should for a device it can't
    /// take after all (a second of what there's only one of).
    /// </summary>
    public abstract Task StartAsync(Device device);

    public override string ToString() => Name;
}

/// <summary>A driver for one type of device (PciFunction, say): it's only offered devices of that type.</summary>
internal abstract class Driver<TDevice> : Driver where TDevice : Device
{
    public sealed override bool Accepts(Device device) => device is TDevice && base.Accepts(device);

    public sealed override Task StartAsync(Device device) => StartAsync((TDevice)device);

    protected abstract Task StartAsync(TDevice device);
}
