using System.Threading.Tasks;
using Csos.Kernel.Devices;

namespace Csos.Kernel.Usb;

/// <summary>
/// What every USB device goes through once its host controller has addressed it, whatever the
/// controller: reading what it is, choosing its first configuration, and adding it and its
/// interfaces to the device tree, where drivers bind to them. Only the event loop touches it.
/// </summary>
internal static class UsbBus
{
    /// <summary>The language strings are read in, if a device has it: US English.</summary>
    private const ushort English = 0x0409;

    /// <summary>
    /// Reads the addressed device's descriptors, adds it to the device tree under the parent (its
    /// host controller's device, or its hub), configures it, and adds its interfaces under it.
    /// If it can't be configured, it stays in the tree without them, and this throws.
    /// </summary>
    public static async Task AttachAsync(Device parent, UsbDevice device)
    {
        // The first 8 bytes say how big endpoint 0's packets are (all a full speed device's first packet may hold).
        byte[] start = await device.GetDescriptorAsync(UsbDescriptorType.Device, 0, 8);
        if (start.Length < 8)
            throw new UsbException($"its device descriptor's first packet was {start.Length} bytes");
        int maxPacketSize0 = device.Speed == UsbSpeed.Super ? 1 << start[7] : start[7];
        if (maxPacketSize0 != device.MaxPacketSize0)
        {
            await device.Controller.SetMaxPacketSize0Async(device, maxPacketSize0);
            device.MaxPacketSize0 = maxPacketSize0;
        }
        device.Descriptor = new UsbDeviceDescriptor(await device.GetDescriptorAsync(UsbDescriptorType.Device, 0, UsbDeviceDescriptor.Size));
        await ReadNamesAsync(device);
        DeviceTree.Add(parent, device);
        Log.WriteLine($"csos: {device.Name}: {device.Description}");

        if (device.Descriptor.ConfigurationCount == 0)
            throw new UsbException("it has no configurations");
        byte[] header = await device.GetDescriptorAsync(UsbDescriptorType.Configuration, 0, UsbConfigurationDescriptor.HeaderSize);
        if (header.Length < UsbConfigurationDescriptor.HeaderSize)
            throw new UsbException($"its configuration descriptor was {header.Length} bytes");
        int total = UsbConfigurationDescriptor.TotalLength(header);
        var configuration = new UsbConfigurationDescriptor(await device.GetDescriptorAsync(UsbDescriptorType.Configuration, 0, (ushort)total));

        await device.Controller.ConfigureEndpointsAsync(device, configuration);
        await device.ControlOutAsync(new UsbSetupPacket(UsbSetupPacket.HostToDevice, UsbSetupPacket.SetConfiguration, configuration.Value, 0, 0));
        device.Configuration = configuration;

        foreach (var descriptor in configuration.Interfaces)
        {
            if (descriptor.AlternateSetting != 0)
                continue;
            string name = descriptor.NameIndex != 0 ? await ReadStringAsync(device, descriptor.NameIndex) : "";
            DeviceTree.Add(device, new UsbInterface(device, descriptor, name));
        }
    }

    /// <summary>The device has been unplugged: its transfers fail, and it and its interfaces (and whatever's under them) leave the device tree.</summary>
    public static void Detach(UsbDevice device)
    {
        device.Disconnected = true;
        if (device.Parent != null)
            DeviceTree.Remove(device);
        Log.WriteLine($"csos: {device.Name}: disconnected");
    }

    /// <summary>Reads the manufacturer's and product's names, if it has them; a device that won't say is still used.</summary>
    private static async Task ReadNamesAsync(UsbDevice device)
    {
        try
        {
            if (device.Descriptor.ManufacturerIndex != 0)
                device.Manufacturer = await ReadStringAsync(device, device.Descriptor.ManufacturerIndex);
            if (device.Descriptor.ProductIndex != 0)
                device.Product = await ReadStringAsync(device, device.Descriptor.ProductIndex);
        }
        catch (UsbStallException)
        {
        }
    }

    /// <summary>The string with the index, in English if it has that, otherwise its first language.</summary>
    private static async Task<string> ReadStringAsync(UsbDevice device, byte index)
    {
        // String 0 lists the languages it has.
        byte[] languages = await device.GetDescriptorAsync(UsbDescriptorType.String, 0, 255);
        ushort language = English;
        bool hasEnglish = false;
        for (int i = 2; i + 1 < languages.Length; i += 2)
            hasEnglish |= Descriptors.Read16(languages, i) == English;
        if (!hasEnglish && languages.Length >= 4)
            language = Descriptors.Read16(languages, 2);
        return Descriptors.ReadString(await device.GetDescriptorAsync(UsbDescriptorType.String, index, 255, language));
    }
}
