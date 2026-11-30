using System;
using Csos.Kernel.Acpi;
using Csos.Kernel.Devices;
using Csos.Kernel.Pci;

namespace Csos.Kernel.Drivers.Virtio;

/// <summary>
/// How a virtio device is reached: its status, features, queues, notifications, interrupts and
/// device-specific configuration, over PCI (VirtioPciTransport) or memory-mapped registers
/// (VirtioMmioTransport). Everything above it (VirtioDevice, Virtqueue, the drivers) is the same
/// for both.
/// </summary>
internal abstract class VirtioTransport
{
    protected VirtioTransport(Device device) => Device = device;

    /// <summary>The device in the tree it's the transport of.</summary>
    public Device Device { get; }

    public abstract VirtioDeviceType DeviceType { get; }

    /// <summary>How its interrupts come, for the log: "MSI-X", "gsi 16", "polled".</summary>
    public abstract string InterruptDescription { get; }

    public abstract byte Status { get; set; }

    /// <summary>The features the device offers (64 bits).</summary>
    public abstract ulong DeviceFeatures { get; }

    /// <summary>Tells the device the features the driver uses.</summary>
    public abstract void SetDriverFeatures(ulong features);

    /// <summary>The most entries the queue can have; 0 if there's no such queue.</summary>
    public abstract ushort MaxQueueSize(ushort queue);

    /// <summary>Gets ready to give count queues interrupts (allocating what they need), before they're set up.</summary>
    public abstract void PrepareInterrupts(int count);

    /// <summary>
    /// Gives the queue its size and its rings' physical addresses, routes its interrupt to it (if
    /// it can have one), and enables it. Returns whether its interrupts will come.
    /// </summary>
    public abstract bool SetUpQueue(Virtqueue queue, ulong descriptors, ulong driverArea, ulong deviceArea);

    /// <summary>Tells the device the queue has new buffers.</summary>
    public abstract void Notify(ushort queue);

    /// <summary>A counter the device changes whenever it changes its configuration.</summary>
    protected abstract byte ConfigGeneration { get; }

    public abstract byte DeviceRead8(int offset);
    public abstract ushort DeviceRead16(int offset);
    public abstract uint DeviceRead32(int offset);
    public abstract void DeviceWrite8(int offset, byte value);
    public abstract void DeviceWrite32(int offset, uint value);

    /// <summary>A 64-bit configuration field, as two 32-bit reads (read it inside ReadDeviceConfiguration).</summary>
    public ulong DeviceRead64(int offset) => DeviceRead32(offset) | (ulong)DeviceRead32(offset + 4) << 32;

    /// <summary>
    /// Reads the device-specific configuration with read, again until the configuration
    /// generation is the same before and after: a value spanning several registers can't be
    /// read halfway through the device changing it.
    /// </summary>
    public T ReadDeviceConfiguration<T>(Func<T> read)
    {
        while (true)
        {
            byte before = ConfigGeneration;
            T value = read();
            if (ConfigGeneration == before)
                return value;
        }
    }

    /// <summary>The virtio device type of a device in the tree; None if it isn't one a transport here can reach.</summary>
    public static VirtioDeviceType TypeOf(Device device) => device switch
    {
        PciFunction function => VirtioPciTransport.TypeOf(function),
        _ when VirtioMmioTransport.IsVirtioMmio(device) => VirtioMmioTransport.ReadDeviceType(device),
        _ => VirtioDeviceType.None,
    };

    /// <summary>The transport for a device TypeOf says is virtio.</summary>
    public static VirtioTransport Create(Device device) => device switch
    {
        PciFunction function => new VirtioPciTransport(function),
        _ when VirtioMmioTransport.IsVirtioMmio(device) => new VirtioMmioTransport(device),
        _ => throw new ArgumentException($"{device} isn't a virtio device"),
    };
}
