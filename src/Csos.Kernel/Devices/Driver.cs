using System.Threading.Tasks;

namespace Csos.Kernel.Devices;

/// <summary>
/// Drives some kind of device. <see cref="DeviceTree"/> offers it each device without a driver;
/// the first registered driver that matches a device starts it, on the event loop.
/// </summary>
internal abstract class Driver
{
    public abstract string Name { get; }

    /// <summary>Whether it drives the device. It only looks: nothing may be touched yet.</summary>
    public abstract bool Matches(Device device);

    /// <summary>
    /// Takes the device over. The device is started when the task completes, or failed if it
    /// throws (and its driver should have left it alone).
    /// </summary>
    public abstract Task StartAsync(Device device);

    public override string ToString() => Name;
}

/// <summary>A driver for one kind of device (PciFunction, say): it's only offered devices of that type.</summary>
internal abstract class Driver<TDevice> : Driver where TDevice : Device
{
    public sealed override bool Matches(Device device) => device is TDevice typed && Matches(typed);

    public sealed override Task StartAsync(Device device) => StartAsync((TDevice)device);

    protected abstract bool Matches(TDevice device);

    protected abstract Task StartAsync(TDevice device);
}
