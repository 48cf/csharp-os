using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Csos.Kernel.Devices;
using Csos.Kernel.Memory;

namespace Csos.Kernel.Drivers.Virtio;

/// <summary>A virtio entropy device (virtio-rng): random bytes from the host, one request queue of buffers it fills.</summary>
internal sealed class VirtioEntropySource(VirtioDevice device)
{
    public VirtioDevice Device { get; } = device;

    /// <summary>count random bytes (the device may fill a buffer only partly: it's asked again for the rest).</summary>
    public async Task<byte[]> ReadAsync(int count)
    {
        var result = new byte[count];
        using var buffer = new DmaBuffer((ulong)count);
        int filled = 0;
        while (filled < count)
        {
            uint written = await Device.Queues[0].SubmitAsync(new VirtqueueBuffer(buffer.Physical, (uint)(count - filled), deviceWritable: true));
            if (written == 0)
                throw new InvalidOperationException("the device gave no bytes");
            byte[] bytes = buffer.Read(0, (int)written);
            for (int i = 0; i < bytes.Length && filled < count; i++)
                result[filled++] = bytes[i];
        }
        return result;
    }
}

[Driver]
internal sealed class VirtioEntropyDriver : VirtioDriver
{
    /// <summary>The entropy devices started.</summary>
    public static List<VirtioEntropySource> Sources { get; } = new();

    public override string Name => "virtio-rng";
    public override DeviceMatch[] Matches { get; } = [new VirtioMatch(VirtioDeviceType.Entropy)];
    protected override int QueueCount => 1;

    protected override async Task StartAsync(VirtioDevice device)
    {
        var source = new VirtioEntropySource(device);
        byte[] bytes = await source.ReadAsync(16);
        var hex = new string[bytes.Length];
        for (int i = 0; i < hex.Length; i++)
            hex[i] = bytes[i].ToString("x2");
        Log.WriteLine($"csos: virtio-rng: {device.Transport.Device.Path} ({device.Transport.InterruptDescription}): {string.Join("", hex)}");
        Sources.Add(source);
    }
}
