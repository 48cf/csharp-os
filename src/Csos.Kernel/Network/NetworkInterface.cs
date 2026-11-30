using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Csos.Kernel.Devices;

namespace Csos.Kernel.Network;

/// <summary>
/// An Ethernet adapter, as the network stack sees it: a node of the device tree, under the
/// device that provides it (a NIC's driver adds one under the NIC), which sends and receives
/// whole frames. Its driver implements <see cref="TransmitAsync"/>, hands up what arrives with
/// <see cref="Receive"/>, and adds it with <see cref="NetworkInterfaces.Add"/>. Only the event
/// loop touches it.
/// </summary>
internal abstract class NetworkInterface : Device
{
    private string _name = "";
    private IPv4Configuration _ipv4;
    // Those waiting for it to be configured.
    private readonly List<TaskCompletionSource> _configuredWaiters = new();

    protected NetworkInterface() => Arp = new Arp(this);

    /// <summary>Its name, which NetworkInterfaces gives it: "net0".</summary>
    public override string Name => _name;

    public abstract MacAddress MacAddress { get; }

    /// <summary>The most bytes a frame carries after its Ethernet header.</summary>
    public virtual int Mtu => 1500;

    /// <summary>Its IPv4 address, subnet and gateway; null until it's configured (by DHCP, say).</summary>
    public IPv4Configuration IPv4
    {
        get => _ipv4;
        set
        {
            _ipv4 = value;
            Log.WriteLine(value == null ? $"csos: {Name}: no IPv4 address" : $"csos: {Name}: IPv4 {value}");
            if (value == null)
                return;
            foreach (var waiter in _configuredWaiters)
                waiter.TrySetResult();
            _configuredWaiters.Clear();
        }
    }

    /// <summary>Completes once it has an IPv4 configuration: now, if it has one.</summary>
    public Task WhenIPv4Configured()
    {
        if (_ipv4 != null)
            return Task.CompletedTask;
        var waiter = new TaskCompletionSource();
        _configuredWaiters.Add(waiter);
        return waiter.Task;
    }

    /// <summary>The MAC addresses of the hosts on its link.</summary>
    internal Arp Arp { get; }

    /// <summary>Whether it's connected to anything, as far as it knows.</summary>
    public virtual bool LinkUp => true;

    public ulong FramesReceived { get; private set; }
    public ulong FramesSent { get; private set; }

    /// <summary>Frames received that nothing here could take: an EtherType nothing speaks, a malformed header.</summary>
    public ulong FramesUnhandled { get; private set; }

    public override string Description =>
        $"Ethernet {MacAddress}, MTU {Mtu}{(LinkUp ? "" : ", link down")}{(IPv4 != null ? $", IPv4 {IPv4}" : "")}";

    /// <summary>
    /// Sends the frame: the Ethernet header and its payload, without the frame check sequence
    /// (the adapter adds it, and pads frames shorter than the shortest). Completes once the
    /// adapter is done with it.
    /// </summary>
    protected abstract Task TransmitAsync(Packet frame);

    /// <summary>The driver received a frame (without its frame check sequence): hands it up the stack. On the event loop.</summary>
    protected void Receive(Packet frame)
    {
        FramesReceived++;
        try
        {
            Ethernet.Receive(this, frame);
        }
        catch (Exception e)
        {
            FramesUnhandled++;
            Log.WriteLine($"csos: {Name}: a received frame failed: {e.Message}");
        }
    }

    internal Task TransmitFrameAsync(Packet frame)
    {
        if (frame.Length > Ethernet.HeaderLength + Mtu)
            throw new ArgumentException($"a {frame.Length}-byte frame, over {Name}'s MTU of {Mtu}");
        FramesSent++;
        return TransmitAsync(frame);
    }

    internal void CountUnhandled() => FramesUnhandled++;

    internal void SetName(string name) => _name = name;

    protected internal override void OnRemoved() => NetworkInterfaces.Remove(this);
}
