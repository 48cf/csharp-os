using System.Collections.Generic;
using System.Threading.Tasks;
using Csos.Kernel.Devices;
using Csos.Kernel.Memory;

namespace Csos.Kernel.Usb;

/// <summary>
/// A device on a USB bus: in the device tree under its host controller (or, behind a hub, under
/// the hub), named for the port it's on ("usb0-3"). Its host controller addresses it and then
/// has <see cref="UsbBus"/> read what it is and configure it, which adds its interfaces under it:
/// those are what drivers bind to.
/// </summary>
internal sealed class UsbDevice : Device
{
    private readonly string _name;

    internal UsbDevice(UsbHostController controller, string name, UsbSpeed speed, int rootPort)
    {
        Controller = controller;
        _name = name;
        Speed = speed;
        RootPort = rootPort;
        // What endpoint 0 takes until the device descriptor says: 8 bytes is all every low and
        // full speed device must take, and high and super speed ones take exactly these.
        MaxPacketSize0 = speed switch
        {
            UsbSpeed.Low or UsbSpeed.Full => 8,
            UsbSpeed.High => 64,
            _ => 512,
        };
    }

    public UsbHostController Controller { get; }

    public override string Name => _name;

    public UsbSpeed Speed { get; }

    /// <summary>The host controller's port it's on (or its hubs are on), from 1.</summary>
    public int RootPort { get; }

    /// <summary>The largest packet endpoint 0 takes.</summary>
    public int MaxPacketSize0 { get; internal set; }

    /// <summary>What it says it is; null until it's been read.</summary>
    public UsbDeviceDescriptor Descriptor { get; internal set; }

    /// <summary>The configuration it's in; null until it's configured.</summary>
    public UsbConfigurationDescriptor Configuration { get; internal set; }

    /// <summary>Its strings: "" if it has none.</summary>
    public string Manufacturer { get; internal set; } = "";
    public string Product { get; internal set; } = "";

    /// <summary>Whether it's been unplugged: its transfers fail.</summary>
    public bool Disconnected { get; internal set; }

    /// <summary>What its host controller keeps for it (an xHCI's device slot).</summary>
    internal object HostControllerState { get; set; }

    public ushort VendorId => Descriptor?.VendorId ?? 0;
    public ushort ProductId => Descriptor?.ProductId ?? 0;

    public override string Description
    {
        get
        {
            string text = Descriptor == null ? "USB device" : $"{VendorId:x4}:{ProductId:x4}";
            // "QEMU USB Keyboard" by "QEMU" says its maker once.
            string name = Product.StartsWith(Manufacturer) ? Product : (Manufacturer + " " + Product).Trim();
            if (name.Length > 0)
                text += $" \"{name}\"";
            if (Descriptor != null && Descriptor.Class != 0)
                text += $", {UsbClasses.Name(Descriptor.Class, Descriptor.Subclass, Descriptor.Protocol)}";
            text += $", {UsbClasses.SpeedName(Speed)}";
            if (Disconnected)
                text += ", disconnected";
            return text;
        }
    }

    /// <summary>A control transfer from the device, on endpoint 0: what it sent (as many bytes as it did, up to the setup's length).</summary>
    public async Task<byte[]> ControlInAsync(UsbSetupPacket setup)
    {
        using var data = new DmaBuffer(setup.Length == 0 ? 1UL : setup.Length);
        int transferred = await Controller.ControlTransferAsync(this, setup, setup.Length == 0 ? null : data);
        return data.Read(0, transferred);
    }

    /// <summary>A control transfer to the device, on endpoint 0, with the data (setup's length of it), if any.</summary>
    public async Task ControlOutAsync(UsbSetupPacket setup, byte[] bytes = null)
    {
        if (setup.Length == 0)
        {
            await Controller.ControlTransferAsync(this, setup, null);
            return;
        }
        using var data = new DmaBuffer(setup.Length);
        data.CopyFrom(0, bytes, 0, setup.Length);
        await Controller.ControlTransferAsync(this, setup, data);
    }

    /// <summary>Its descriptor of the type and index: as many bytes as it has, up to length.</summary>
    public Task<byte[]> GetDescriptorAsync(UsbDescriptorType type, byte index, ushort length, ushort language = 0) =>
        ControlInAsync(UsbSetupPacket.GetDescriptorOf(type, index, length, language));
}

/// <summary>
/// One of a configured device's interfaces (its first alternate setting): what a function of the
/// device is (a keyboard, a disk), with the endpoints it uses. It's in the device tree under its
/// device, named for its configuration and number ("usb0-3:1.0"), and drivers bind to it by
/// what it is (<see cref="UsbDriver"/>).
/// </summary>
internal sealed class UsbInterface : Device
{
    private readonly List<UsbEndpoint> _endpoints = new();

    internal UsbInterface(UsbDevice device, UsbInterfaceDescriptor descriptor, string name)
    {
        UsbDevice = device;
        Descriptor = descriptor;
        InterfaceName = name;
        foreach (var endpoint in descriptor.Endpoints)
        {
            var resource = new UsbEndpoint(this, endpoint);
            _endpoints.Add(resource);
            AddResource(resource);
        }
    }

    public UsbDevice UsbDevice { get; }
    public UsbInterfaceDescriptor Descriptor { get; }
    /// <summary>What its string descriptor calls it; "" if nothing.</summary>
    public string InterfaceName { get; }

    public byte Number => Descriptor.Number;
    public byte Class => Descriptor.Class;
    public byte Subclass => Descriptor.Subclass;
    public byte Protocol => Descriptor.Protocol;

    public IReadOnlyList<UsbEndpoint> Endpoints => _endpoints;

    public override string Name => $"{UsbDevice.Name}:{UsbDevice.Configuration.Value}.{Number}";

    public override string Description =>
        UsbClasses.Name(Class, Subclass, Protocol) + (InterfaceName.Length > 0 ? $" \"{InterfaceName}\"" : "");

    /// <summary>Its first endpoint of the type, in the direction; null if it has none.</summary>
    public UsbEndpoint FindEndpoint(UsbTransferType type, bool isIn)
    {
        foreach (var endpoint in _endpoints)
        {
            if (endpoint.Descriptor.TransferType == type && endpoint.Descriptor.IsIn == isIn)
                return endpoint;
        }
        return null;
    }

    /// <summary>A class request to the interface (its number as the index), from it: what it sent.</summary>
    public Task<byte[]> ClassInAsync(byte request, ushort value, ushort length) =>
        UsbDevice.ControlInAsync(new UsbSetupPacket(UsbSetupPacket.DeviceToHost | UsbSetupPacket.Class | UsbSetupPacket.ToInterface, request, value, Number, length));

    /// <summary>A class request to the interface (its number as the index), with the data if any.</summary>
    public Task ClassOutAsync(byte request, ushort value, byte[] data = null) =>
        UsbDevice.ControlOutAsync(new UsbSetupPacket(UsbSetupPacket.HostToDevice | UsbSetupPacket.Class | UsbSetupPacket.ToInterface, request, value, Number, (ushort)(data?.Length ?? 0)), data);
}

/// <summary>
/// An endpoint of an interface: where its data comes from or goes to, other than endpoint 0's
/// control transfers. It's among its interface's resources, as a function's BARs are among its.
/// </summary>
internal sealed class UsbEndpoint : DeviceResource
{
    internal UsbEndpoint(UsbInterface usbInterface, UsbEndpointDescriptor descriptor)
    {
        Interface = usbInterface;
        Descriptor = descriptor;
    }

    public UsbInterface Interface { get; }
    public UsbDevice Device => Interface.UsbDevice;
    public UsbEndpointDescriptor Descriptor { get; }

    /// <summary>
    /// One transfer: the memory the list describes goes to the device (OUT), or is filled from
    /// it (IN), by the host controller directly. Completes with how many bytes moved: for IN,
    /// maybe fewer, when the device ends the transfer with a short packet. An interrupt IN
    /// endpoint's completes when the device has something to say.
    /// </summary>
    public Task<int> TransferAsync(ScatterGatherList data) => Device.Controller.TransferAsync(this, data);

    /// <summary>
    /// Clears the endpoint's halt (a stall), on the device (CLEAR_FEATURE ENDPOINT_HALT) and on
    /// the host controller, whose state of it (the data toggle) starts over as the device's does.
    /// Transfers on it fail meanwhile.
    /// </summary>
    public async Task ClearHaltAsync()
    {
        const ushort EndpointHalt = 0;
        await Device.ControlOutAsync(new UsbSetupPacket(UsbSetupPacket.HostToDevice | UsbSetupPacket.Standard | UsbSetupPacket.ToEndpoint,
            UsbSetupPacket.ClearFeature, EndpointHalt, Descriptor.Address, 0));
        await Device.Controller.ResetEndpointAsync(this);
    }

    public override string ToString() => Descriptor.ToString();
}
