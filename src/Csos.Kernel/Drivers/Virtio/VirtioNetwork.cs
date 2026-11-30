using System;
using System.Threading.Tasks;
using Csos.Kernel.Memory;
using Csos.Kernel.Network;
using Csos.Kernel.Tasks;

namespace Csos.Kernel.Drivers.Virtio;

/// <summary>
/// A virtio network device (virtio-net): an Ethernet adapter with a receive queue, whose
/// buffers the device fills with frames, and a transmit queue, which it sends from. Each frame
/// comes after a header (12 bytes, with VERSION_1) that would say what the device offloads:
/// nothing, since no offload is asked for, so it's all zeroes going out, and ignored coming in.
/// Every buffer holds a whole frame (without MRG_RXBUF, a frame is never split across them).
/// </summary>
internal sealed class VirtioNetworkInterface : NetworkInterface
{
    private const int ReceiveQueue = 0, TransmitQueue = 1;

    /// <summary>virtio_net_hdr's length (with num_buffers, which VERSION_1 always has).</summary>
    private const int HeaderLength = 12;

    /// <summary>A buffer's size: the header and the longest frame (1514 bytes), rounded up.</summary>
    private const int BufferSize = 2048;

    /// <summary>The most buffers each queue is given.</summary>
    private const int MaxBuffers = 64;

    // In the configuration: the MAC address (6 bytes at 0, with MAC), the status (16 bits at 6, with STATUS).
    private const ushort StatusLinkUp = 1;

    private readonly VirtioDevice _device;
    // The transmit buffers that are free: each a stretch of BufferSize bytes of a DMA buffer, from the offset.
    private readonly AsyncQueue<(DmaBuffer Buffer, ulong Offset)> _freeTransmitBuffers;

    public VirtioNetworkInterface(VirtioDevice device)
    {
        _device = device;
        var transport = device.Transport;
        if (device.HasFeature(VirtioNetworkDriver.FeatureMac))
        {
            var mac = new byte[6];
            transport.ReadDeviceConfiguration(() =>
            {
                for (int i = 0; i < mac.Length; i++)
                    mac[i] = transport.DeviceRead8(i);
                return 0;
            });
            MacAddress = MacAddress.FromBytes(mac);
        }
        else
        {
            // A locally administered address of its own, from the clock: the device has none to give.
            ulong ticks = Clock.Ticks;
            MacAddress = MacAddress.FromBytes([0x02, 0x00, 0x00, (byte)(ticks >> 16), (byte)(ticks >> 8), (byte)ticks]);
        }
        _freeTransmitBuffers = new AsyncQueue<(DmaBuffer, ulong)>(BufferCount(TransmitQueue));
    }

    public override MacAddress MacAddress { get; }

    public override bool LinkUp =>
        !_device.HasFeature(VirtioNetworkDriver.FeatureStatus) || (_device.Transport.DeviceRead16(6) & StatusLinkUp) != 0;

    public override string Description => "virtio network, " + base.Description;

    /// <summary>Gives the device its receive buffers, each awaited (and given back once its frame is handed up) by a loop of its own; and gets the transmit buffers ready. After DRIVER_OK.</summary>
    public void Start()
    {
        // The device has them as long as it's running: they're never freed.
        int transmitCount = BufferCount(TransmitQueue);
        var transmitBuffers = new DmaBuffer((ulong)(transmitCount * BufferSize));
        for (int i = 0; i < transmitCount; i++)
            _freeTransmitBuffers.TryAdd((transmitBuffers, (ulong)(i * BufferSize)));

        int receiveCount = BufferCount(ReceiveQueue);
        var receiveBuffers = new DmaBuffer((ulong)(receiveCount * BufferSize));
        for (int i = 0; i < receiveCount; i++)
            _ = ReceiveAsync(receiveBuffers, (ulong)(i * BufferSize));
    }

    protected override async Task TransmitAsync(Packet frame)
    {
        if (frame.Length > BufferSize - HeaderLength)
            throw new ArgumentException($"a {frame.Length}-byte frame doesn't fit a transmit buffer");
        var free = await _freeTransmitBuffers.TakeAsync();
        try
        {
            // The header's all zeroes: no checksum to fill in, no segmentation.
            free.Buffer.Write(free.Offset, new byte[HeaderLength]);
            free.Buffer.Write(free.Offset + HeaderLength, frame.ToArray());
            await _device.Queues[TransmitQueue].SubmitAsync(
                new VirtqueueBuffer(free.Buffer.Physical + free.Offset, (uint)(HeaderLength + frame.Length), deviceWritable: false));
        }
        finally
        {
            _freeTransmitBuffers.TryAdd(free);
        }
    }

    private async Task ReceiveAsync(DmaBuffer buffers, ulong offset)
    {
        try
        {
            while (true)
            {
                uint written = await _device.Queues[ReceiveQueue].SubmitAsync(new VirtqueueBuffer(buffers.Physical + offset, BufferSize, deviceWritable: true));
                if (written <= HeaderLength || written > BufferSize)
                    continue;
                int length = (int)written - HeaderLength;
                Receive(Packet.Received(buffers.Read(offset + HeaderLength, length), length));
            }
        }
        catch (Exception e)
        {
            Log.WriteLine($"csos: {Name}: stopped receiving: {e.Message}");
        }
    }

    private int BufferCount(int queue)
    {
        int size = _device.Queues[queue].Size;
        return size < MaxBuffers ? size : MaxBuffers;
    }
}

/// <summary>Drives virtio network devices: each is a network interface, under the virtio device in the device tree.</summary>
internal sealed class VirtioNetworkDriver : VirtioDriver
{
    public const ulong FeatureMac = 1UL << 5, FeatureStatus = 1UL << 16;

    public override string Name => "virtio-net";
    protected override VirtioDeviceType DeviceType => VirtioDeviceType.Network;
    protected override ulong WantedFeatures => FeatureMac | FeatureStatus;
    // The receive queue and the transmit queue (the control queue's only there with CTRL_VQ).
    protected override int QueueCount => 2;

    protected override Task StartAsync(VirtioDevice device)
    {
        var netif = new VirtioNetworkInterface(device);
        Log.WriteLine($"csos: virtio-net: {device.Transport.Device.Path} ({device.Transport.InterruptDescription})");
        netif.Start();
        NetworkInterfaces.Add(device.Transport.Device, netif);
        return Task.CompletedTask;
    }
}
