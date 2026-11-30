using System;
using System.Collections.Generic;

namespace Csos.Kernel.Usb;

/// <summary>How fast a device talks: what its port negotiated.</summary>
internal enum UsbSpeed
{
    /// <summary>USB 1's 1.5 Mb/s.</summary>
    Low,
    /// <summary>USB 1's 12 Mb/s.</summary>
    Full,
    /// <summary>USB 2's 480 Mb/s.</summary>
    High,
    /// <summary>USB 3's 5 Gb/s (and faster).</summary>
    Super,
}

/// <summary>The kinds of standard descriptor, and the HID class's.</summary>
internal enum UsbDescriptorType : byte
{
    Device = 1,
    Configuration = 2,
    String = 3,
    Interface = 4,
    Endpoint = 5,
    Hid = 0x21,
    HidReport = 0x22,
}

/// <summary>How an endpoint moves data.</summary>
internal enum UsbTransferType : byte
{
    Control = 0,
    Isochronous = 1,
    Bulk = 2,
    Interrupt = 3,
}

/// <summary>
/// What starts a control transfer: eight bytes saying which way the data goes, to whom (the
/// device, an interface, an endpoint), the request, its value and index, and how many bytes
/// the data stage has.
/// </summary>
internal readonly struct UsbSetupPacket(byte requestType, byte request, ushort value, ushort index, ushort length)
{
    // bmRequestType: bit 7 the direction; bits 5-6 standard, class or vendor; bits 0-4 the recipient.
    public const byte DeviceToHost = 0x80, HostToDevice = 0x00;
    public const byte Standard = 0x00, Class = 0x20, Vendor = 0x40;
    public const byte ToDevice = 0x00, ToInterface = 0x01, ToEndpoint = 0x02;

    // Standard requests.
    public const byte GetStatus = 0, ClearFeature = 1, SetFeature = 3, SetAddress = 5;
    public const byte GetDescriptor = 6, SetDescriptor = 7, GetConfiguration = 8, SetConfiguration = 9;
    public const byte GetInterface = 10, SetInterface = 11;

    public byte RequestType { get; } = requestType;
    public byte Request { get; } = request;
    public ushort Value { get; } = value;
    public ushort Index { get; } = index;
    public ushort Length { get; } = length;

    /// <summary>Whether the data stage (if there's one) comes from the device.</summary>
    public bool IsIn => (RequestType & DeviceToHost) != 0;

    /// <summary>The eight bytes, as a little-endian 64-bit value: what goes on the wire.</summary>
    public ulong ToUInt64() =>
        RequestType | (ulong)Request << 8 | (ulong)Value << 16 | (ulong)Index << 32 | (ulong)Length << 48;

    /// <summary>GET_DESCRIPTOR: the descriptor of the type, the index-th of them (for a string, in the language).</summary>
    public static UsbSetupPacket GetDescriptorOf(UsbDescriptorType type, byte index, ushort length, ushort language = 0, byte recipient = ToDevice) =>
        new((byte)(DeviceToHost | Standard | recipient), GetDescriptor, (ushort)((int)type << 8 | index), language, length);

    public override string ToString() => $"request 0x{RequestType:x2}/0x{Request:x2}, value 0x{Value:x4}, index 0x{Index:x4}, length {Length}";
}

/// <summary>What a device says it is, in its device descriptor (18 bytes).</summary>
internal sealed class UsbDeviceDescriptor
{
    public const int Size = 18;

    public UsbDeviceDescriptor(byte[] bytes)
    {
        if (bytes.Length < Size || bytes[1] != (byte)UsbDescriptorType.Device)
            throw new UsbException($"a {bytes.Length}-byte device descriptor, of type {(bytes.Length > 1 ? bytes[1] : 0)}");
        UsbVersion = Descriptors.Read16(bytes, 2);
        Class = bytes[4];
        Subclass = bytes[5];
        Protocol = bytes[6];
        MaxPacketSize0 = bytes[7];
        VendorId = Descriptors.Read16(bytes, 8);
        ProductId = Descriptors.Read16(bytes, 10);
        DeviceVersion = Descriptors.Read16(bytes, 12);
        ManufacturerIndex = bytes[14];
        ProductIndex = bytes[15];
        SerialNumberIndex = bytes[16];
        ConfigurationCount = bytes[17];
    }

    /// <summary>The USB version it conforms to, in BCD: 0x0200 for 2.0.</summary>
    public ushort UsbVersion { get; }
    /// <summary>Its class; 0 if each interface says its own (most devices).</summary>
    public byte Class { get; }
    public byte Subclass { get; }
    public byte Protocol { get; }
    /// <summary>The largest packet endpoint 0 takes. For a USB 3 device, it's 2 to this power.</summary>
    public byte MaxPacketSize0 { get; }
    public ushort VendorId { get; }
    public ushort ProductId { get; }
    /// <summary>Its release number, in BCD.</summary>
    public ushort DeviceVersion { get; }
    /// <summary>Indexes of the string descriptors with these; 0 for none.</summary>
    public byte ManufacturerIndex { get; }
    public byte ProductIndex { get; }
    public byte SerialNumberIndex { get; }
    public byte ConfigurationCount { get; }
}

/// <summary>An endpoint, as an interface descriptor lists it: its address, how it transfers, its packet size and polling interval.</summary>
internal sealed class UsbEndpointDescriptor
{
    public UsbEndpointDescriptor(byte[] bytes, int offset)
    {
        Address = bytes[offset + 2];
        Attributes = bytes[offset + 3];
        ushort maxPacket = Descriptors.Read16(bytes, offset + 4);
        MaxPacketSize = (ushort)(maxPacket & 0x7FF);
        // High-speed periodic endpoints may move up to 3 packets per microframe.
        ExtraTransactions = (byte)((maxPacket >> 11) & 3);
        Interval = bytes[offset + 6];
    }

    /// <summary>bEndpointAddress: the number (bits 0-3), and the direction (bit 7: IN).</summary>
    public byte Address { get; }
    public byte Attributes { get; }
    public ushort MaxPacketSize { get; }
    public byte ExtraTransactions { get; }
    /// <summary>bInterval: how often it's polled, in frames or (as 2 to its power less 1) microframes, by its speed.</summary>
    public byte Interval { get; }

    public int Number => Address & 0x0F;
    public bool IsIn => (Address & 0x80) != 0;
    public UsbTransferType TransferType => (UsbTransferType)(Attributes & 3);

    private string TypeName => TransferType switch
    {
        UsbTransferType.Control => "control",
        UsbTransferType.Isochronous => "isochronous",
        UsbTransferType.Bulk => "bulk",
        _ => "interrupt",
    };

    public override string ToString() =>
        $"endpoint {Number} {(IsIn ? "in" : "out")}, {TypeName}, {MaxPacketSize} bytes{(TransferType == UsbTransferType.Interrupt ? $", interval {Interval}" : "")}";
}

/// <summary>
/// An interface (one alternate setting of it), as a configuration descriptor lists it: its
/// class, its endpoints, and the class's own descriptors that come with it (a HID descriptor).
/// </summary>
internal sealed class UsbInterfaceDescriptor
{
    private readonly List<UsbEndpointDescriptor> _endpoints = new();
    private readonly List<byte[]> _classDescriptors = new();

    public UsbInterfaceDescriptor(byte[] bytes, int offset)
    {
        Number = bytes[offset + 2];
        AlternateSetting = bytes[offset + 3];
        Class = bytes[offset + 5];
        Subclass = bytes[offset + 6];
        Protocol = bytes[offset + 7];
        NameIndex = bytes[offset + 8];
    }

    public byte Number { get; }
    public byte AlternateSetting { get; }
    public byte Class { get; }
    public byte Subclass { get; }
    public byte Protocol { get; }
    /// <summary>The index of the string descriptor naming it; 0 for none.</summary>
    public byte NameIndex { get; }

    public IReadOnlyList<UsbEndpointDescriptor> Endpoints => _endpoints;

    /// <summary>The descriptors after it that aren't endpoints or interfaces (each whole, with its length and type): its class's.</summary>
    public IReadOnlyList<byte[]> ClassDescriptors => _classDescriptors;

    /// <summary>Its class's descriptor of the type; null if there's none.</summary>
    public byte[] FindClassDescriptor(UsbDescriptorType type)
    {
        foreach (var descriptor in _classDescriptors)
        {
            if (descriptor[1] == (byte)type)
                return descriptor;
        }
        return null;
    }

    internal void AddEndpoint(UsbEndpointDescriptor endpoint) => _endpoints.Add(endpoint);
    internal void AddClassDescriptor(byte[] descriptor) => _classDescriptors.Add(descriptor);
}

/// <summary>
/// A configuration: its descriptor, and everything after it that GET_DESCRIPTOR returns with it
/// (its interfaces, each followed by its class's descriptors and its endpoints).
/// </summary>
internal sealed class UsbConfigurationDescriptor
{
    public const int HeaderSize = 9;

    private readonly List<UsbInterfaceDescriptor> _interfaces = new();

    public UsbConfigurationDescriptor(byte[] bytes)
    {
        if (bytes.Length < HeaderSize || bytes[1] != (byte)UsbDescriptorType.Configuration)
            throw new UsbException($"a {bytes.Length}-byte configuration descriptor, of type {(bytes.Length > 1 ? bytes[1] : 0)}");
        Value = bytes[5];
        Attributes = bytes[7];
        MaxPower = bytes[8];

        UsbInterfaceDescriptor current = null;
        for (int offset = bytes[0]; offset + 2 <= bytes.Length;)
        {
            int length = bytes[offset];
            if (length < 2 || offset + length > bytes.Length)
                throw new UsbException($"a {length}-byte descriptor at byte {offset} of a {bytes.Length}-byte configuration");
            switch ((UsbDescriptorType)bytes[offset + 1])
            {
                case UsbDescriptorType.Interface when length >= 9:
                    current = new UsbInterfaceDescriptor(bytes, offset);
                    _interfaces.Add(current);
                    break;
                case UsbDescriptorType.Endpoint when length >= 7:
                    current?.AddEndpoint(new UsbEndpointDescriptor(bytes, offset));
                    break;
                default:
                    if (current != null)
                    {
                        var descriptor = new byte[length];
                        for (int i = 0; i < length; i++)
                            descriptor[i] = bytes[offset + i];
                        current.AddClassDescriptor(descriptor);
                    }
                    break;
            }
            offset += length;
        }
    }

    /// <summary>bConfigurationValue: what SET_CONFIGURATION is given to choose it.</summary>
    public byte Value { get; }
    /// <summary>Bit 6: self-powered; bit 5: remote wakeup.</summary>
    public byte Attributes { get; }
    /// <summary>The most current it draws from the bus, in 2 mA units (8 mA at super speed).</summary>
    public byte MaxPower { get; }

    /// <summary>Every interface's every alternate setting, in order.</summary>
    public IReadOnlyList<UsbInterfaceDescriptor> Interfaces => _interfaces;

    /// <summary>The total length of a configuration whose first 9 bytes are these (wTotalLength).</summary>
    public static int TotalLength(byte[] header) => Descriptors.Read16(header, 2);
}

internal static class Descriptors
{
    public static ushort Read16(byte[] bytes, int offset) => (ushort)(bytes[offset] | bytes[offset + 1] << 8);

    /// <summary>A string descriptor's text: UTF-16LE after its two-byte header.</summary>
    public static string ReadString(byte[] bytes)
    {
        if (bytes.Length < 2 || bytes[1] != (byte)UsbDescriptorType.String)
            return "";
        int length = bytes[0] < bytes.Length ? bytes[0] : bytes.Length;
        var chars = new char[(length - 2) / 2];
        for (int i = 0; i < chars.Length; i++)
            chars[i] = (char)Read16(bytes, 2 + i * 2);
        return new string(chars).Trim();
    }
}

/// <summary>A transfer, or a device, failed.</summary>
internal class UsbException(string message) : Exception(message)
{
}

/// <summary>An endpoint refused a request (it stalled): the request isn't supported, or the endpoint is halted.</summary>
internal sealed class UsbStallException(string message) : UsbException(message)
{
}
