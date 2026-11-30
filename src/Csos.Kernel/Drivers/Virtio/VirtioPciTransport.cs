using System;
using System.Threading;
using Csos.Kernel.Devices;
using Csos.Kernel.Interrupts;
using Csos.Kernel.Memory;
using Csos.Kernel.Pci;

namespace Csos.Kernel.Drivers.Virtio;

/// <summary>
/// Virtio over PCI (virtio 1.x, "modern"): vendor-specific capabilities point into the
/// function's BARs at the common configuration (features, status, queues), where to notify a
/// queue, the ISR status, and the device-specific configuration. Each queue gets an MSI-X vector
/// of its own, if there are enough; otherwise they share the function's legacy interrupt (INTx),
/// if it's routed; otherwise they're polled. All little-endian, which x86 is too.
/// </summary>
internal sealed unsafe class VirtioPciTransport : VirtioTransport
{
    // Vendor-specific capability (ID 9) types.
    private const byte CommonConfiguration = 1, NotifyConfiguration = 2, IsrConfiguration = 3, DeviceConfiguration = 4;

    // The common configuration's registers.
    private const int DeviceFeatureSelect = 0x00, DeviceFeature = 0x04, DriverFeatureSelect = 0x08, DriverFeature = 0x0C;
    private const int ConfigMsixVector = 0x10, NumQueues = 0x12, DeviceStatus = 0x14, ConfigGenerationRegister = 0x15;
    private const int QueueSelect = 0x16, QueueSize = 0x18, QueueMsixVector = 0x1A, QueueEnable = 0x1C;
    private const int QueueNotifyOffset = 0x1E, QueueDescriptors = 0x20, QueueDriver = 0x28, QueueDevice = 0x30;

    /// <summary>What an MSI-X vector register reads as when the device couldn't take the vector, and what turns one off.</summary>
    private const ushort NoVector = 0xFFFF;

    private readonly PciFunction _function;
    private readonly byte* _common, _notify, _isr, _device;
    private readonly uint _notifyMultiplier, _deviceLength;
    private ushort[] _notifyOffsets = new ushort[0];
    private IrqPin[] _vectors = new IrqPin[0];
    private int _interruptQueues;
    // With the legacy interrupt: the queues it's for (an array, so the handler doesn't allocate).
    private bool _legacy;
    private Virtqueue[] _legacyQueues = new Virtqueue[0];

    /// <summary>Finds the function's virtio capabilities and maps what they point at. Throws if one it needs isn't there.</summary>
    public VirtioPciTransport(PciFunction function) : base(function)
    {
        _function = function;
        function.Command = (ushort)(function.Command | PciFunction.MemorySpaceEnable | PciFunction.BusMasterEnable);
        foreach (var capability in function.Capabilities)
        {
            if (capability.Extended || capability.Id != 0x09)
                continue;
            int at = capability.Offset;
            byte type = function.Read8(at + 3);
            // The first capability of each type is the one to use.
            bool wanted = type switch
            {
                CommonConfiguration => _common == null,
                NotifyConfiguration => _notify == null,
                IsrConfiguration => _isr == null,
                DeviceConfiguration => _device == null,
                _ => false,
            };
            int barIndex = function.Read8(at + 4);
            if (!wanted || barIndex > 5 || function.Bar(barIndex) is not MemoryResource bar)
                continue;
            uint offset = function.Read32(at + 8), length = function.Read32(at + 12);
            if (offset + (ulong)length > bar.Length)
                continue;
            byte* mapped = (byte*)KernelAddressSpace.MapPhysical(bar.Start + offset, length, CacheMode.Uncached);
            switch (type)
            {
                case CommonConfiguration: _common = mapped; break;
                case NotifyConfiguration: _notify = mapped; _notifyMultiplier = function.Read32(at + 16); break;
                case IsrConfiguration: _isr = mapped; break;
                case DeviceConfiguration: _device = mapped; _deviceLength = length; break;
            }
        }
        if (_common == null || _notify == null || _isr == null)
            throw new InvalidOperationException("it doesn't have virtio 1.0's PCI capabilities (common configuration, notify, ISR)");
    }

    /// <summary>The virtio device type of a PCI function; None if it isn't a virtio device.</summary>
    public static VirtioDeviceType TypeOf(PciFunction function)
    {
        if (function.VendorId != 0x1AF4)
            return VirtioDeviceType.None;
        // Modern devices: 0x1040 plus the type.
        if (function.DeviceId >= 0x1040 && function.DeviceId <= 0x107F)
            return (VirtioDeviceType)(function.DeviceId - 0x1040);
        // Transitional devices (with a legacy interface too) say in their subsystem ID.
        if (function.DeviceId >= 0x1000 && function.DeviceId <= 0x103F)
            return (VirtioDeviceType)function.Read16(0x2E);
        return VirtioDeviceType.None;
    }

    public override VirtioDeviceType DeviceType => TypeOf(_function);

    public override string InterruptDescription =>
        _interruptQueues == 0 ? "polled" : _legacy ? $"INTx, {_function.LegacyInterrupt}" : "MSI-X";

    public override byte Status
    {
        get => Volatile.Read(ref _common[DeviceStatus]);
        set => Volatile.Write(ref _common[DeviceStatus], value);
    }

    public override ulong DeviceFeatures
    {
        get
        {
            Write32(DeviceFeatureSelect, 0);
            ulong low = Read32(DeviceFeature);
            Write32(DeviceFeatureSelect, 1);
            return low | (ulong)Read32(DeviceFeature) << 32;
        }
    }

    public override void SetDriverFeatures(ulong features)
    {
        Write32(DriverFeatureSelect, 0);
        Write32(DriverFeature, (uint)features);
        Write32(DriverFeatureSelect, 1);
        Write32(DriverFeature, (uint)(features >> 32));
    }

    public override ushort MaxQueueSize(ushort queue)
    {
        if (queue >= Read16(NumQueues))
            return 0;
        Write16(QueueSelect, queue);
        return Read16(QueueSize);
    }

    /// <summary>
    /// An MSI-X vector per queue, if there are enough (virtio doesn't use plain MSI); otherwise
    /// the legacy interrupt, if it's routed; otherwise the queues are polled.
    /// </summary>
    public override void PrepareInterrupts(int count)
    {
        _notifyOffsets = new ushort[count];
        if (MessageInterrupts.Controller != null && MessageSignaledInterrupts.MsiXCount(_function) >= count)
        {
            _vectors = MessageSignaledInterrupts.Enable(_function, count, out _);
            // Configuration changes aren't watched.
            Write16(ConfigMsixVector, NoVector);
        }
        else if (_function.LegacyInterrupt != null)
        {
            _legacy = true;
            _function.Command = (ushort)(_function.Command & ~PciFunction.InterruptDisable);
            var (pin, configuration) = (_function.LegacyInterrupt.Pin, _function.LegacyInterrupt.Configuration);
            pin.Configure(configuration);
            pin.Subscribe($"virtio:{_function.Address}", OnLegacyInterrupt);
        }
    }

    /// <summary>
    /// In the interrupt: the ISR status says whether it was this device's (the line may be
    /// shared), and reading it deasserts the line. Bit 0: a queue has used buffers.
    /// </summary>
    private IrqResult OnLegacyInterrupt()
    {
        byte isr = Volatile.Read(ref *_isr);
        if (isr == 0)
            return IrqResult.NotMine;
        if ((isr & 1) != 0)
        {
            var queues = _legacyQueues;
            for (int i = 0; i < queues.Length; i++)
                queues[i].Interrupted();
        }
        return IrqResult.Handled;
    }

    public override bool SetUpQueue(Virtqueue queue, ulong descriptors, ulong driverArea, ulong deviceArea)
    {
        ushort index = queue.Index;
        Write16(QueueSelect, index);
        Write16(QueueSize, queue.Size);
        bool interrupt = false;
        if (index < _vectors.Length)
        {
            // The MSI-X table entry's index; it reads back as NoVector if the device couldn't take it.
            Write16(QueueMsixVector, index);
            interrupt = Read16(QueueMsixVector) == index;
        }
        Write64(QueueDescriptors, descriptors);
        Write64(QueueDriver, driverArea);
        Write64(QueueDevice, deviceArea);
        if (index < _notifyOffsets.Length)
            _notifyOffsets[index] = Read16(QueueNotifyOffset);
        Write16(QueueEnable, 1);
        if (_legacy)
        {
            var queues = new Virtqueue[_legacyQueues.Length + 1];
            for (int i = 0; i < _legacyQueues.Length; i++)
                queues[i] = _legacyQueues[i];
            queues[queues.Length - 1] = queue;
            _legacyQueues = queues;
            _interruptQueues++;
            return true;
        }
        if (interrupt)
        {
            var pin = _vectors[index];
            pin.Configure(new IrqConfiguration(TriggerMode.Edge, Polarity.High));
            pin.Subscribe($"virtio:{_function.Address}:{index}", () =>
            {
                queue.Interrupted();
                return IrqResult.Handled;
            });
            _interruptQueues++;
        }
        return interrupt;
    }

    public override void Notify(ushort queue) =>
        Volatile.Write(ref *(ushort*)(_notify + (ulong)_notifyOffsets[queue] * _notifyMultiplier), queue);

    protected override byte ConfigGeneration => Volatile.Read(ref _common[ConfigGenerationRegister]);

    public override byte DeviceRead8(int offset) => Volatile.Read(ref *DevicePointer(offset, 1));
    public override ushort DeviceRead16(int offset) => Volatile.Read(ref *(ushort*)DevicePointer(offset, 2));
    public override uint DeviceRead32(int offset) => Volatile.Read(ref *(uint*)DevicePointer(offset, 4));
    public override void DeviceWrite8(int offset, byte value) => Volatile.Write(ref *DevicePointer(offset, 1), value);
    public override void DeviceWrite32(int offset, uint value) => Volatile.Write(ref *(uint*)DevicePointer(offset, 4), value);

    private byte* DevicePointer(int offset, int width)
    {
        if (_device == null || offset < 0 || (uint)(offset + width) > _deviceLength)
            throw new ArgumentOutOfRangeException(nameof(offset), $"byte {offset} of a {(_device == null ? 0 : _deviceLength)}-byte device configuration");
        return _device + offset;
    }

    private ushort Read16(int register) => Volatile.Read(ref *(ushort*)(_common + register));
    private uint Read32(int register) => Volatile.Read(ref *(uint*)(_common + register));
    private void Write16(int register, ushort value) => Volatile.Write(ref *(ushort*)(_common + register), value);
    private void Write32(int register, uint value) => Volatile.Write(ref *(uint*)(_common + register), value);

    /// <summary>A 64-bit register, as two 32-bit writes (the low half first), as the spec allows.</summary>
    private void Write64(int register, ulong value)
    {
        Write32(register, (uint)value);
        Write32(register + 4, (uint)(value >> 32));
    }
}
