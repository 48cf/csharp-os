using System;
using System.Threading.Tasks;
using Csos.Kernel.Devices;
using Csos.Kernel.Input;
using Csos.Kernel.Memory;
using Csos.Kernel.Usb;

namespace Csos.Kernel.Drivers.Usb;

/// <summary>
/// A USB HID interface's input: a keyboard, a mouse, a tablet, or several at once (a keyboard
/// with a touchpad, each its own report). Its report descriptor says how its reports are laid
/// out; each report from its interrupt IN endpoint is read by it. A keyboard's report has the
/// modifiers as bits and the other keys down in an array, by their usages (which
/// <see cref="Key"/>'s values are); a pointer's has buttons, X and Y (moves, or a position in
/// their logical range), and maybe a wheel.
/// </summary>
internal sealed class UsbHidDevice : InputDevice
{
    private const uint KeyboardPage = 0x07, GenericDesktopPage = 0x01, ButtonPage = 0x09;
    private const uint UsageX = 0x30, UsageY = 0x31, UsageWheel = 0x38;
    private const uint ErrorRollOver = 0x01, LastErrorUsage = 0x03;

    private readonly UsbInterface _interface;
    private readonly UsbEndpoint _endpoint;
    private readonly HidReportDescriptor _descriptor;
    private readonly bool _keyboard, _pointer;
    // Which keys the last keyboard report had down, by usage.
    private readonly bool[] _keysDown = new bool[256];

    public UsbHidDevice(UsbInterface usbInterface, UsbEndpoint endpoint, HidReportDescriptor descriptor)
    {
        _interface = usbInterface;
        _endpoint = endpoint;
        _descriptor = descriptor;
        foreach (var field in descriptor.Fields)
        {
            uint page = PageOf(field);
            _keyboard |= page == KeyboardPage;
            _pointer |= page == GenericDesktopPage && !field.IsArray && (field.Usage & 0xFFFF) is UsageX or UsageY;
        }
    }

    /// <summary>Whether it reports anything this driver understands.</summary>
    public bool IsUseful => _keyboard || _pointer;

    public override string Description
    {
        get
        {
            string what = _keyboard && _pointer ? "keyboard and pointer" : _keyboard ? "keyboard" : "pointer";
            string name = _interface.UsbDevice.Product;
            return $"USB HID {what}{(name.Length > 0 ? $", \"{name}\"" : "")}";
        }
    }

    /// <summary>Reads reports for as long as the device's there. On the event loop.</summary>
    public async Task RunAsync()
    {
        int length = Math.Max(_descriptor.MaxInputLength, _endpoint.Descriptor.MaxPacketSize);
        using var buffer = new DmaBuffer((ulong)length);
        var data = ScatterGatherList.Of(buffer, 0, (ulong)length);
        try
        {
            while (true)
            {
                int read = await _endpoint.TransferAsync(data);
                if (read > 0)
                    Handle(buffer.Read(0, read));
            }
        }
        catch (UsbException e)
        {
            ReleaseKeys();
            if (!_interface.UsbDevice.Disconnected)
                Log.WriteLine($"csos: {Name}: stopped reading reports: {e.Message}");
        }
    }

    private void Handle(byte[] report)
    {
        byte id = _descriptor.UsesReportIds ? report[0] : (byte)0;
        int start = _descriptor.UsesReportIds ? 1 : 0;
        if (_keyboard)
            HandleKeys(report, id, start);
        if (_pointer)
            HandlePointer(report, id, start);
    }

    /// <summary>Reports the keys that went down or up since the last report (of the keys the report has).</summary>
    private void HandleKeys(byte[] report, byte id, int start)
    {
        var down = new bool[256];
        bool any = false;
        foreach (var field in _descriptor.Fields)
        {
            if (field.ReportId != id || PageOf(field) != KeyboardPage)
                continue;
            any = true;
            if (!field.IsArray)
            {
                uint usage = field.Usage & 0xFFFF;
                if (usage < 256 && field.Read(report, start) != 0)
                    down[usage] = true;
                continue;
            }
            for (int slot = 0; slot < field.Count; slot++)
            {
                uint usage = field.UsageOfValue(field.Read(report, start, slot));
                if (usage >> 16 != KeyboardPage)
                    continue;
                usage &= 0xFFFF;
                // Too many keys down to say which: the report says nothing about the keys.
                if (usage is >= ErrorRollOver and <= LastErrorUsage)
                    return;
                if (usage < 256)
                    down[usage] = true;
            }
        }
        if (!any)
            return;
        for (int usage = 4; usage < 256; usage++)
        {
            if (down[usage] != _keysDown[usage])
            {
                _keysDown[usage] = down[usage];
                ReportKey((Key)usage, down[usage]);
            }
        }
    }

    /// <summary>Reports the pointer's motion or position, its buttons and its wheel, if the report has them.</summary>
    private void HandlePointer(byte[] report, byte id, int start)
    {
        HidField x = null, y = null;
        int wheel = 0;
        var buttons = PointerButtons.None;
        foreach (var field in _descriptor.Fields)
        {
            if (field.ReportId != id || field.IsArray)
                continue;
            uint page = PageOf(field), usage = field.Usage & 0xFFFF;
            if (page == GenericDesktopPage && usage == UsageX)
                x = field;
            else if (page == GenericDesktopPage && usage == UsageY)
                y = field;
            else if (page == GenericDesktopPage && usage == UsageWheel)
                wheel = -field.Read(report, start); // positive is away from the user, in HID
            else if (page == ButtonPage && usage is >= 1 and <= 3 && field.Read(report, start) != 0)
                buttons |= usage switch { 1 => PointerButtons.Left, 2 => PointerButtons.Right, _ => PointerButtons.Middle };
        }
        if (x == null || y == null)
            return;
        if (x.IsRelative)
            ReportRelative(x.Read(report, start), y.Read(report, start), wheel, buttons);
        else
            ReportAbsolute(x.Read(report, start) - x.LogicalMinimum, y.Read(report, start) - y.LogicalMinimum,
                x.LogicalMaximum - x.LogicalMinimum, y.LogicalMaximum - y.LogicalMinimum, wheel, buttons);
    }

    /// <summary>The keyboard's gone: the keys it had down go up, so none stay held.</summary>
    private void ReleaseKeys()
    {
        for (int usage = 0; usage < 256; usage++)
        {
            if (_keysDown[usage])
            {
                _keysDown[usage] = false;
                ReportKey((Key)usage, false);
            }
        }
    }

    private static uint PageOf(HidField field) =>
        (field.IsArray ? (field.Usages.Length > 0 ? field.Usages[0] : field.UsageMinimum) : field.Usage) >> 16;
}

/// <summary>
/// Drives USB HID interfaces that are keyboards or pointers: reads the report descriptor,
/// has the device report only on changes (SET_IDLE 0) and with its report protocol, and adds
/// an input device under the interface.
/// </summary>
[Driver]
internal sealed class UsbHidDriver : Driver<UsbInterface>
{
    // HID class requests.
    private const byte SetIdle = 0x0A, SetProtocol = 0x0B;
    private const ushort ReportProtocol = 1;

    public override string Name => "usb-hid";

    public override DeviceMatch[] Matches { get; } = [UsbMatch.Class(UsbClasses.Hid)];

    protected override async Task StartAsync(UsbInterface device)
    {
        var endpoint = device.FindEndpoint(UsbTransferType.Interrupt, isIn: true)
            ?? throw new UsbException("it has no interrupt IN endpoint");
        // The HID descriptor: bNumDescriptors at 5, then each descriptor's type and length; the report descriptor is one.
        byte[] hid = device.Descriptor.FindClassDescriptor(UsbDescriptorType.Hid)
            ?? throw new UsbException("it has no HID descriptor");
        int reportLength = 0;
        for (int i = 6; i + 2 < hid.Length && i < 6 + 3 * hid[5]; i += 3)
        {
            if (hid[i] == (byte)UsbDescriptorType.HidReport)
                reportLength = Descriptors.Read16(hid, i + 1);
        }
        if (reportLength == 0)
            throw new UsbException("its HID descriptor lists no report descriptor");
        byte[] report = await device.UsbDevice.ControlInAsync(UsbSetupPacket.GetDescriptorOf(
            UsbDescriptorType.HidReport, 0, (ushort)reportLength, device.Number, UsbSetupPacket.ToInterface));
        var descriptor = new HidReportDescriptor(report);

        // A boot device may still be in the boot protocol the firmware chose; and devices that
        // don't support idle rates stall SET_IDLE, which is fine.
        if (device.Subclass == 1)
            await device.ClassOutAsync(SetProtocol, ReportProtocol);
        try
        {
            await device.ClassOutAsync(SetIdle, 0);
        }
        catch (UsbStallException)
        {
        }

        var input = new UsbHidDevice(device, endpoint, descriptor);
        if (!input.IsUseful)
        {
            Log.WriteLine($"csos: usb-hid: {device.Path}: neither a keyboard nor a pointer, left alone");
            return;
        }
        InputDevices.Add(device, input);
        _ = input.RunAsync();
    }
}
