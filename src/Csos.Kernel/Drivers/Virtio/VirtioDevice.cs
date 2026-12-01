using System;
using System.Threading.Tasks;
using Csos.Hardware;
using Csos.Kernel.Devices;

namespace Csos.Kernel.Drivers.Virtio;

/// <summary>Virtio's device types (the subsystem ID of a transitional PCI device; 0x1040 less a modern one's device ID).</summary>
internal enum VirtioDeviceType : ushort
{
    None = 0,
    Network = 1,
    Block = 2,
    Console = 3,
    Entropy = 4,
    MemoryBalloon = 5,
    Scsi = 8,
    Gpu = 16,
    Input = 18,
}

/// <summary>
/// A virtio device, as its driver sees it once it's started: the transport, the features both
/// sides agreed on, and its queues.
/// </summary>
internal sealed class VirtioDevice
{
    // Device status bits.
    private const byte Acknowledge = 1, DriverLoaded = 2, DriverOk = 4, FeaturesOk = 8, Failed = 128;

    /// <summary>VIRTIO_F_VERSION_1: the device is virtio 1.0 or later (not legacy). Always required.</summary>
    public const ulong Version1 = 1UL << 32;

    /// <summary>VIRTIO_F_INDIRECT_DESC: a chain may go in a table of descriptors of its own. Taken if offered.</summary>
    public const ulong IndirectDescriptors = 1UL << 28;

    /// <summary>The most entries a queue is given (fewer if the device's maximum is smaller).</summary>
    private const ushort MaxQueueSize = 128;

    private VirtioDevice(VirtioTransport transport) => Transport = transport;

    public VirtioTransport Transport { get; }
    /// <summary>The features both sides agreed on.</summary>
    public ulong Features { get; private set; }
    public Virtqueue[] Queues { get; private set; }

    public bool HasFeature(ulong feature) => (Features & feature) != 0;

    /// <summary>
    /// Initializes the device as virtio says, up to (not including) DRIVER_OK: resets it,
    /// acknowledges it, agrees on the features (those it offers of the wanted ones, VERSION_1,
    /// which it must, and indirect descriptors, if it can), and sets up the queues with their interrupts.
    /// </summary>
    public static VirtioDevice Initialize(VirtioTransport transport, ulong wantedFeatures, int queueCount)
    {
        var device = new VirtioDevice(transport);
        try
        {
            device.Reset();
            transport.Status = Acknowledge;
            transport.Status = Acknowledge | DriverLoaded;
            device.NegotiateFeatures(wantedFeatures | Version1 | IndirectDescriptors);
            device.SetUpQueues(queueCount);
            return device;
        }
        catch
        {
            device.Fail();
            throw;
        }
    }

    /// <summary>Tells the device the driver is ready: from now on, its queues may be used.</summary>
    public void Start() => Transport.Status |= DriverOk;

    /// <summary>Tells the device the driver has given up on it.</summary>
    public void Fail() => Transport.Status |= Failed;

    private void Reset()
    {
        Transport.Status = 0;
        // The device has reset when it reads back 0.
        for (int i = 0; Transport.Status != 0; i++)
        {
            if (i == 1_000_000)
                throw new InvalidOperationException("it didn't reset");
            Cpu.Pause();
        }
    }

    private void NegotiateFeatures(ulong wanted)
    {
        ulong offered = Transport.DeviceFeatures;
        if ((offered & Version1) == 0)
            throw new InvalidOperationException("it's a legacy virtio device (no VERSION_1)");
        Features = offered & wanted;
        Transport.SetDriverFeatures(Features);
        Transport.Status |= FeaturesOk;
        if ((Transport.Status & FeaturesOk) == 0)
            throw new InvalidOperationException($"it didn't accept the features 0x{Features:x}");
    }

    private void SetUpQueues(int count)
    {
        Transport.PrepareInterrupts(count);
        Queues = new Virtqueue[count];
        for (ushort i = 0; i < count; i++)
        {
            ushort maximum = Transport.MaxQueueSize(i);
            if (maximum == 0)
                throw new InvalidOperationException($"it has no queue {i}");
            // Split queues' sizes are powers of 2.
            ushort size = 1;
            while (size * 2 <= maximum && size * 2 <= MaxQueueSize)
                size *= 2;
            Queues[i] = new Virtqueue(Transport, i, size, HasFeature(IndirectDescriptors));
        }
    }
}

/// <summary>
/// A driver for one type of virtio device, over whichever transport reaches it (PCI, MMIO).
/// Starting a device initializes it (the features the driver wants, its queues), lets the
/// driver configure it, sets DRIVER_OK, and then has the driver use it; a failure marks the
/// device failed.
/// </summary>
internal abstract class VirtioDriver : Driver
{
    protected abstract VirtioDeviceType DeviceType { get; }

    /// <summary>The device-specific features the driver can use (VERSION_1 is always asked for).</summary>
    protected virtual ulong WantedFeatures => 0;

    protected abstract int QueueCount { get; }

    public sealed override bool Matches(Device device) => VirtioTransport.TypeOf(device) == DeviceType;

    public sealed override async Task StartAsync(Device tree)
    {
        var device = VirtioDevice.Initialize(VirtioTransport.Create(tree), WantedFeatures, QueueCount);
        try
        {
            Configure(device);
            device.Start();
            await StartAsync(device);
        }
        catch
        {
            device.Fail();
            throw;
        }
    }

    /// <summary>Before DRIVER_OK: anything the device needs before its queues are used.</summary>
    protected virtual void Configure(VirtioDevice device)
    {
    }

    /// <summary>After DRIVER_OK: the device is the driver's.</summary>
    protected abstract Task StartAsync(VirtioDevice device);
}
