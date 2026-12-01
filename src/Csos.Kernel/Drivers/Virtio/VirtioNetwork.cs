using System;
using System.Threading.Tasks;
using Csos.Kernel.Devices;
using Csos.Kernel.Memory;
using Csos.Kernel.Network;
using Csos.Kernel.Tasks;

namespace Csos.Kernel.Drivers.Virtio;

/// <summary>
/// A virtio network device (virtio-net): an Ethernet adapter with a receive queue, whose
/// buffers the device fills with frames, and a transmit queue, which it sends from. Each frame
/// comes after a header (12 bytes, with VERSION_1) that would say what the device offloads:
/// nothing, since no offload is asked for, so it's all zeroes going out, and ignored coming in.
/// Every receive buffer holds a whole frame (without MRG_RXBUF, a frame is never split across
/// them), and is handed up the stack as the packet: its place is taken by a new one. A frame
/// goes out as it is, from the packet's memory, after a header of zeroes they all share.
/// </summary>
internal sealed class VirtioNetworkInterface : NetworkInterface, IDisposable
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
    // The header every frame goes out after: all zeroes, which the device only reads.
    private readonly DmaBuffer _transmitHeader = new(HeaderLength);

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
            ulong ticks = Clock.Now;
            MacAddress = MacAddress.FromBytes([0x02, 0x00, 0x00, (byte)(ticks >> 16), (byte)(ticks >> 8), (byte)ticks]);
        }
    }

    public override MacAddress MacAddress { get; }

    public override bool LinkUp =>
        !_device.HasFeature(VirtioNetworkDriver.FeatureStatus) || (_device.Transport.DeviceRead16(6) & StatusLinkUp) != 0;

    public override string Description => "virtio network, " + base.Description;

    /// <summary>Frees the transmit header: only once the device has been reset, so it no longer uses it.</summary>
    public void Dispose() => _transmitHeader.Dispose();

    /// <summary>Gives the device its receive buffers, each awaited (and replaced, once its frame is handed up) by a loop of its own. After DRIVER_OK.</summary>
    public void Start()
    {
        for (int i = 0; i < BufferCount(ReceiveQueue); i++)
            _ = ReceiveAsync();
    }

    protected override async Task TransmitAsync(Packet frame)
    {
        var data = frame.ScatterGather;
        var chain = new VirtqueueBuffer[1 + data.Count];
        chain[0] = new VirtqueueBuffer(_transmitHeader.Physical, HeaderLength, deviceWritable: false);
        for (int i = 0; i < data.Count; i++)
            chain[1 + i] = new VirtqueueBuffer(data[i].Physical, (uint)data[i].Length, deviceWritable: false);
        await _device.Queues[TransmitQueue].SubmitAsync(chain);
        // The frame's memory is the device's until now: holding it keeps it alive.
        Csos.Runtime.GC.KeepAlive(data);
    }

    private async Task ReceiveAsync()
    {
        try
        {
            while (true)
            {
                var buffer = new IoBuffer(BufferSize);
                var data = buffer.ScatterGather;
                var chain = new VirtqueueBuffer[data.Count];
                for (int i = 0; i < data.Count; i++)
                    chain[i] = new VirtqueueBuffer(data[i].Physical, (uint)data[i].Length, deviceWritable: true);
                uint written = await _device.Queues[ReceiveQueue].SubmitAsync(chain);
                if (written <= HeaderLength || written > BufferSize)
                    continue;
                Receive(Packet.Received(buffer, HeaderLength, (int)written - HeaderLength));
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
        return Math.Min(size, MaxBuffers);
    }
}

/// <summary>Drives virtio network devices: each is a network interface, under the virtio device in the device tree.</summary>
[Driver]
internal sealed class VirtioNetworkDriver : VirtioDriver
{
    public const ulong FeatureMac = 1UL << 5, FeatureStatus = 1UL << 16;

    public override string Name => "virtio-net";
    public override DeviceMatch[] Matches { get; } = [new VirtioMatch(VirtioDeviceType.Network)];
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
