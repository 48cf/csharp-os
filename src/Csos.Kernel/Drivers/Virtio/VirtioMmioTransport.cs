using System;
using System.Collections.Generic;
using System.Threading;
using Csos.Kernel.Acpi;
using Csos.Kernel.Devices;
using Csos.Kernel.Fdt;
using Csos.Kernel.Interrupts;
using Csos.Kernel.Memory;

namespace Csos.Kernel.Drivers.Virtio;

/// <summary>
/// Virtio over memory-mapped registers (virtio-mmio, version 2: the modern interface), as
/// machines without PCI have it: the ACPI namespace (LNRO0005) or the device tree (virtio,mmio)
/// describes each device with its registers and one interrupt, shared by its queues (the
/// interrupt status register says what happened, and is acknowledged).
/// </summary>
internal sealed unsafe class VirtioMmioTransport : VirtioTransport
{
    // How the firmware describes a virtio-mmio device.
    private static readonly AcpiId s_acpiId = new("LNRO0005");
    private static readonly FdtCompatible s_compatible = new("virtio,mmio");
    private const uint Magic = 0x7472_6976; // "virt"

    private const int MagicValue = 0x000, Version = 0x004, DeviceId = 0x008;
    private const int DeviceFeatures_ = 0x010, DeviceFeaturesSelect = 0x014, DriverFeatures = 0x020, DriverFeaturesSelect = 0x024;
    private const int QueueSelect = 0x030, QueueSizeMax = 0x034, QueueSize = 0x038, QueueReady = 0x044, QueueNotify = 0x050;
    private const int InterruptStatus = 0x060, InterruptAcknowledge = 0x064, StatusRegister = 0x070;
    private const int QueueDescriptorsLow = 0x080, QueueDriverLow = 0x090, QueueDeviceLow = 0x0A0;
    private const int ConfigGenerationRegister = 0x0FC, Configuration = 0x100;

    private readonly byte* _registers;
    private readonly uint _length;
    private readonly IrqResource _irq;
    private readonly List<Virtqueue> _queues = new();
    private Virtqueue[] _interruptQueues = [];
    private bool _subscribed;

    public VirtioMmioTransport(Device device) : base(device)
    {
        var registers = Registers(device) ?? throw new InvalidOperationException("it has no registers");
        _length = (uint)registers.Length;
        _registers = (byte*)KernelAddressSpace.MapPhysical(registers.Start, registers.Length, CacheMode.Uncached);
        if (Read32(MagicValue) != Magic)
            throw new InvalidOperationException("its registers don't start with virtio-mmio's magic value");
        if (Read32(Version) != 2)
            throw new InvalidOperationException($"it's virtio-mmio version {Read32(Version)}, not 2 (the legacy interface isn't supported)");
        foreach (var resource in device.Resources)
        {
            if (resource is IrqResource irq)
            {
                _irq = irq;
                break;
            }
        }
    }

    /// <summary>Whether the firmware describes the device as virtio-mmio.</summary>
    public static bool IsVirtioMmio(Device device) => s_acpiId.Accepts(device) || s_compatible.Accepts(device);

    /// <summary>The device type its registers say (reading them has no side effects); None if they don't look like virtio-mmio's.</summary>
    public static VirtioDeviceType ReadDeviceType(Device device)
    {
        var registers = Registers(device);
        if (registers == null || registers.Length < Configuration)
            return VirtioDeviceType.None;
        byte* mapped = (byte*)KernelAddressSpace.MapPhysical(registers.Start, registers.Length, CacheMode.Uncached);
        if (Volatile.Read(ref *(uint*)(mapped + MagicValue)) != Magic)
            return VirtioDeviceType.None;
        // Device ID 0: a placeholder, with no device behind it.
        return (VirtioDeviceType)Volatile.Read(ref *(uint*)(mapped + DeviceId));
    }

    private static MemoryResource Registers(Device device)
    {
        foreach (var resource in device.Resources)
        {
            if (resource is MemoryResource memory && !memory.Window)
                return memory;
        }
        return null;
    }

    public override VirtioDeviceType DeviceType => (VirtioDeviceType)Read32(DeviceId);

    public override string InterruptDescription => _subscribed ? _irq.ToString() : "polled";

    public override byte Status
    {
        get => (byte)Read32(StatusRegister);
        set => Write32(StatusRegister, value);
    }

    public override ulong DeviceFeatures
    {
        get
        {
            Write32(DeviceFeaturesSelect, 0);
            ulong low = Read32(DeviceFeatures_);
            Write32(DeviceFeaturesSelect, 1);
            return low | (ulong)Read32(DeviceFeatures_) << 32;
        }
    }

    public override void SetDriverFeatures(ulong features)
    {
        Write32(DriverFeaturesSelect, 0);
        Write32(DriverFeatures, (uint)features);
        Write32(DriverFeaturesSelect, 1);
        Write32(DriverFeatures, (uint)(features >> 32));
    }

    public override ushort MaxQueueSize(ushort queue)
    {
        Write32(QueueSelect, queue);
        // A queue that's already ready isn't free to set up.
        return Read32(QueueReady) != 0 ? (ushort)0 : (ushort)Read32(QueueSizeMax);
    }

    /// <summary>The device's one interrupt, which every queue's completions come on.</summary>
    public override void PrepareInterrupts(int count)
    {
        if (_irq == null || _subscribed)
            return;
        var (pin, configuration) = (_irq.Pin, _irq.Configuration);
        pin.Configure(configuration);
        pin.Subscribe($"virtio-mmio:{Device.Name}", OnInterrupt);
        _subscribed = true;
    }

    public override bool SetUpQueue(Virtqueue queue, ulong descriptors, ulong driverArea, ulong deviceArea)
    {
        Write32(QueueSelect, queue.Index);
        Write32(QueueSize, queue.Size);
        Write64(QueueDescriptorsLow, descriptors);
        Write64(QueueDriverLow, driverArea);
        Write64(QueueDeviceLow, deviceArea);
        Write32(QueueReady, 1);
        if (!_subscribed)
            return false;
        // The handler walks an array, so it doesn't allocate: a new one each time a queue is added.
        _queues.Add(queue);
        _interruptQueues = _queues.ToArray();
        return true;
    }

    public override void Notify(ushort queue) => Write32(QueueNotify, queue);

    /// <summary>In the interrupt: a used buffer (bit 0) means any queue may have something; acknowledging deasserts the line.</summary>
    private IrqResult OnInterrupt()
    {
        uint status = Read32(InterruptStatus);
        if (status == 0)
            return IrqResult.NotMine;
        Write32(InterruptAcknowledge, status);
        if ((status & 1) != 0)
        {
            var queues = _interruptQueues;
            for (int i = 0; i < queues.Length; i++)
                queues[i].Interrupted();
        }
        return IrqResult.Handled;
    }

    protected override byte ConfigGeneration => (byte)Read32(ConfigGenerationRegister);

    public override byte DeviceRead8(int offset) => Volatile.Read(ref *ConfigurationPointer(offset, 1));
    public override ushort DeviceRead16(int offset) => Volatile.Read(ref *(ushort*)ConfigurationPointer(offset, 2));
    public override uint DeviceRead32(int offset) => Volatile.Read(ref *(uint*)ConfigurationPointer(offset, 4));
    public override void DeviceWrite8(int offset, byte value) => Volatile.Write(ref *ConfigurationPointer(offset, 1), value);
    public override void DeviceWrite32(int offset, uint value) => Volatile.Write(ref *(uint*)ConfigurationPointer(offset, 4), value);

    private byte* ConfigurationPointer(int offset, int width)
    {
        if (offset < 0 || Configuration + (uint)(offset + width) > _length)
            throw new ArgumentOutOfRangeException(nameof(offset), $"byte {offset} of the device configuration");
        return _registers + Configuration + offset;
    }

    private uint Read32(int register) => Volatile.Read(ref *(uint*)(_registers + register));
    private void Write32(int register, uint value) => Volatile.Write(ref *(uint*)(_registers + register), value);

    /// <summary>A 64-bit address, as its low and high registers.</summary>
    private void Write64(int register, ulong value)
    {
        Write32(register, (uint)value);
        Write32(register + 4, (uint)(value >> 32));
    }
}
