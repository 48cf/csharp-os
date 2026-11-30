using System.Collections.Generic;
using Csos.Kernel.Devices;

namespace Csos.Kernel.Network;

/// <summary>The network interfaces drivers have added, each in the device tree. Only the event loop touches them.</summary>
internal static class NetworkInterfaces
{
    private static readonly List<NetworkInterface> s_all = new();
    private static int s_count;

    public static IReadOnlyList<NetworkInterface> All => s_all;

    /// <summary>Names the interface ("net0"), adds it to the device tree under the device that provides it, and has DHCP configure it.</summary>
    public static void Add(Device parent, NetworkInterface netif)
    {
        netif.SetName($"net{s_count++}");
        s_all.Add(netif);
        DeviceTree.Add(parent, netif);
        Log.WriteLine($"csos: {netif.Name}: {netif.Description}, on {parent.Path}");
        DhcpClient.Start(netif);
    }

    /// <summary>The interface is gone (it's left the device tree).</summary>
    internal static void Remove(NetworkInterface netif)
    {
        if (s_all.Remove(netif))
            Log.WriteLine($"csos: {netif.Name}: removed");
    }
}
