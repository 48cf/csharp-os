using System;
using System.Threading.Tasks;
using Csos.Kernel.Devices;
using Csos.Kernel.Input;
using Csos.Kernel.Memory;

namespace Csos.Kernel.Drivers.Virtio;

/// <summary>
/// A virtio input device (virtio-input): a keyboard, a mouse, or a tablet, which reports input
/// events (a type, a code, a value) into the buffers of its event queue, a batch at a time,
/// each batch ended by a SYN_REPORT. Keys are reported as they come; a pointer's motion,
/// buttons and wheel at the end of the batch, as a move (REL_X, REL_Y) or a position (ABS_X,
/// ABS_Y, in the range the configuration says).
/// </summary>
internal sealed class VirtioInputDevice : InputDevice
{
    // Configuration: select (0) and subsel (1) say what the device puts from 8 on, and how many bytes (2).
    private const byte ConfigName = 0x01, ConfigEventBits = 0x11, ConfigAbsInfo = 0x12;

    // Event types, and codes.
    private const ushort EvSyn = 0x00, EvKey = 0x01, EvRel = 0x02, EvAbs = 0x03;
    private const ushort SynReport = 0, RelX = 0x00, RelY = 0x01, RelWheel = 0x08, AbsX = 0x00, AbsY = 0x01;
    private const ushort BtnLeft = 0x110, BtnRight = 0x111, BtnMiddle = 0x112, BtnTouch = 0x14A;

    private const int EventSize = 8;

    /// <summary>The most event buffers the device is given.</summary>
    private const int MaxBuffers = 64;

    private readonly VirtioDevice _device;
    private readonly string _name;
    private readonly bool _absolute;
    private readonly int _minX, _maxX, _minY, _maxY;

    // The batch so far: how far it moved, the wheel, whether the position or the buttons changed.
    private int _deltaX, _deltaY, _wheel;
    private int _x, _y;
    private bool _moved, _positioned, _buttonsChanged;
    private PointerButtons _buttons;

    public VirtioInputDevice(VirtioDevice device)
    {
        _device = device;
        _name = ReadString(ConfigName, 0);
        _absolute = HasEvent(EvAbs, AbsX) && HasEvent(EvAbs, AbsY);
        if (_absolute)
        {
            (_minX, _maxX) = ReadAbsRange(AbsX);
            (_minY, _maxY) = ReadAbsRange(AbsY);
        }
    }

    public override string Description =>
        $"virtio input, \"{_name}\"{(_absolute ? $", absolute: {_minX}-{_maxX} by {_minY}-{_maxY}" : "")}";

    /// <summary>Gives the device its event buffers, each awaited (and given back once read) by a loop of its own. After DRIVER_OK.</summary>
    public void Start()
    {
        var queue = _device.Queues[0];
        int count = Math.Min((int)queue.Size, MaxBuffers);
        // The device has them as long as it's running: they're never freed.
        var buffers = new DmaBuffer((ulong)(count * EventSize));
        for (int i = 0; i < count; i++)
            _ = ReceiveAsync(buffers, (ulong)(i * EventSize));
    }

    private async Task ReceiveAsync(DmaBuffer buffers, ulong offset)
    {
        try
        {
            while (true)
            {
                uint written = await _device.Queues[0].SubmitAsync(new VirtqueueBuffer(buffers.Physical + offset, EventSize, deviceWritable: true));
                if (written < EventSize)
                    continue;
                byte[] e = buffers.Read(offset, EventSize);
                Handle((ushort)(e[0] | e[1] << 8), (ushort)(e[2] | e[3] << 8), e[4] | e[5] << 8 | e[6] << 16 | e[7] << 24);
            }
        }
        catch (Exception e)
        {
            Log.WriteLine($"csos: {Name}: stopped receiving events: {e.Message}");
        }
    }

    private void Handle(ushort type, ushort code, int value)
    {
        switch (type)
        {
            case EvSyn when code == SynReport:
                EndBatch();
                break;
            case EvKey:
                var button = code switch
                {
                    BtnLeft or BtnTouch => PointerButtons.Left,
                    BtnRight => PointerButtons.Right,
                    BtnMiddle => PointerButtons.Middle,
                    _ => PointerButtons.None,
                };
                if (button != PointerButtons.None)
                {
                    _buttons = value != 0 ? _buttons | button : _buttons & ~button;
                    _buttonsChanged = true;
                }
                else
                {
                    var key = KeyOf(code);
                    // Values: 0 released, 1 pressed, 2 repeated.
                    if (key != Key.None)
                        ReportKey(key, pressed: value != 0);
                }
                break;
            case EvRel:
                if (code == RelX)
                    _deltaX += value;
                else if (code == RelY)
                    _deltaY += value;
                else if (code == RelWheel)
                    _wheel -= value; // the wheel counts away from the user as positive
                else
                    break;
                _moved = true;
                break;
            case EvAbs:
                if (code == AbsX)
                    _x = value;
                else if (code == AbsY)
                    _y = value;
                else
                    break;
                _positioned = true;
                break;
        }
    }

    private void EndBatch()
    {
        if (_positioned || (_absolute && (_buttonsChanged || _moved)))
            ReportAbsolute(_x - _minX, _y - _minY, _maxX - _minX, _maxY - _minY, _wheel, _buttons);
        else if (_moved || _buttonsChanged)
            ReportRelative(_deltaX, _deltaY, _wheel, _buttons);
        _deltaX = _deltaY = _wheel = 0;
        _moved = _positioned = _buttonsChanged = false;
    }

    /// <summary>The key an input event code is for: the same numbers as set 1's scan codes up to F12, and others for what set 1 has extended.</summary>
    private static Key KeyOf(ushort code) => code switch
    {
        <= 0x58 => Ps2Keyboard.KeyOf(code),
        96 => Key.KeypadEnter,
        97 => Key.RightControl,
        98 => Key.KeypadSlash,
        99 => Key.PrintScreen,
        100 => Key.RightAlt,
        102 => Key.Home,
        103 => Key.Up,
        104 => Key.PageUp,
        105 => Key.Left,
        106 => Key.Right,
        107 => Key.End,
        108 => Key.Down,
        109 => Key.PageDown,
        110 => Key.Insert,
        111 => Key.Delete,
        119 => Key.Pause,
        125 => Key.LeftMeta,
        126 => Key.RightMeta,
        127 => Key.Menu,
        _ => Key.None,
    };

    /// <summary>Has the configuration show what select and subsel say; returns how many bytes it is.</summary>
    private int Select(byte select, byte subsel)
    {
        var transport = _device.Transport;
        transport.DeviceWrite8(0, select);
        transport.DeviceWrite8(1, subsel);
        return transport.DeviceRead8(2);
    }

    private string ReadString(byte select, byte subsel)
    {
        int size = Select(select, subsel);
        var chars = new char[size];
        int length = 0;
        // Up to the size, or a 0 (QEMU counts the one it ends its names with).
        while (length < size && (chars[length] = (char)_device.Transport.DeviceRead8(8 + length)) != '\0')
            length++;
        return new string(chars, 0, length);
    }

    /// <summary>Whether the device reports the event code of the type.</summary>
    private bool HasEvent(ushort type, ushort code)
    {
        int size = Select(ConfigEventBits, (byte)type);
        return code / 8 < size && (_device.Transport.DeviceRead8(8 + code / 8) & (1 << (code % 8))) != 0;
    }

    /// <summary>An absolute axis's range: its min (at 8) and max (at 12).</summary>
    private (int Min, int Max) ReadAbsRange(ushort axis)
    {
        if (Select(ConfigAbsInfo, (byte)axis) < 8)
            throw new InvalidOperationException($"it has no range for absolute axis {axis}");
        return ((int)_device.Transport.DeviceRead32(8), (int)_device.Transport.DeviceRead32(12));
    }
}

/// <summary>Drives virtio input devices: each is an input device, under the virtio device in the device tree.</summary>
[Driver]
internal sealed class VirtioInputDriver : VirtioDriver
{
    public override string Name => "virtio-input";
    public override DeviceMatch[] Matches { get; } = [new VirtioMatch(VirtioDeviceType.Input)];
    // The event queue, and the status queue (for LEDs; unused).
    protected override int QueueCount => 2;

    protected override Task StartAsync(VirtioDevice device)
    {
        var input = new VirtioInputDevice(device);
        Log.WriteLine($"csos: virtio-input: {device.Transport.Device.Path} ({device.Transport.InterruptDescription})");
        InputDevices.Add(device.Transport.Device, input);
        input.Start();
        return Task.CompletedTask;
    }
}
