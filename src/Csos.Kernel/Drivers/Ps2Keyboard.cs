using System;
using System.Threading.Tasks;
using Csos.Hardware;
using Csos.Hardware.X64;
using Csos.Kernel.Acpi;
using Csos.Kernel.Devices;
using Csos.Kernel.Input;
using Csos.Kernel.Interrupts;

namespace Csos.Kernel.Drivers;

/// <summary>
/// The PS/2 keyboard, on the controller's first port: its interrupt handler turns scan codes
/// (set 1, which the controller translates to) into keys, and reports them.
/// </summary>
internal sealed class Ps2Keyboard : InputDevice
{
    private readonly ushort _dataPort, _statusPort;
    // The last code was 0xE0: the next is an extended key's (arrows, right control, ...).
    private bool _extended;
    // Bytes left of Pause's sequence (E1 1D 45 E1 9D C5), which it sends on its own, with no release.
    private int _pauseBytes;
    private IrqSubscription _subscription;

    public Ps2Keyboard(ushort dataPort, ushort statusPort)
    {
        _dataPort = dataPort;
        _statusPort = statusPort;
    }

    public override string Description => "PS/2 keyboard";

    /// <summary>Starts it interrupting on the pin; Ps2Controller then uses its ports.</summary>
    public void Start(IrqPin pin, IrqConfiguration configuration)
    {
        Ps2Controller.DataPort = _dataPort;
        Ps2Controller.StatusPort = _statusPort;
        // Drop anything the controller has buffered (it holds a few bytes at most).
        for (int i = 0; i < 32 && (Port.In8(_statusPort) & Ps2Controller.OutputFull) != 0; i++)
            Port.In8(_dataPort);
        pin.Configure(configuration);
        _subscription = pin.Subscribe("ps2-keyboard", OnInterrupt);
    }

    private IrqResult OnInterrupt()
    {
        // The controller says whether it has a byte, and whether it's the mouse's; on a shared
        // line, this may not be the keyboard's interrupt at all.
        if ((Port.In8(_statusPort) & (Ps2Controller.OutputFull | Ps2Controller.FromAux)) != Ps2Controller.OutputFull)
            return IrqResult.NotMine;
        HandleScanCode(Port.In8(_dataPort));
        return IrqResult.Handled;
    }

    private void HandleScanCode(byte code)
    {
        if (_pauseBytes > 0)
        {
            if (--_pauseBytes == 0)
            {
                ReportKey(Key.Pause, pressed: true);
                ReportKey(Key.Pause, pressed: false);
            }
            return;
        }
        if (code == 0xE1)
        {
            _pauseBytes = 5;
            return;
        }
        if (code == 0xE0)
        {
            _extended = true;
            return;
        }
        bool extended = _extended;
        _extended = false;
        var key = extended ? ExtendedKey(code & 0x7F) : KeyOf(code & 0x7F);
        if (key != Key.None)
            ReportKey(key, pressed: (code & 0x80) == 0);
    }

    /// <summary>
    /// The key a set 1 scan code (less its release bit) is for. (Their numbers are the same as
    /// the input event codes virtio-input reports, up to F12's: VirtioInput uses it too.)
    /// </summary>
    internal static Key KeyOf(int code) => code switch
    {
        0x01 => Key.Escape,
        >= 0x02 and <= 0x0A => (Key)((int)Key.D1 + code - 0x02),
        0x0B => Key.D0,
        0x0C => Key.Minus,
        0x0D => Key.Equals,
        0x0E => Key.Backspace,
        0x0F => Key.Tab,
        0x10 => Key.Q, 0x11 => Key.W, 0x12 => Key.E, 0x13 => Key.R, 0x14 => Key.T,
        0x15 => Key.Y, 0x16 => Key.U, 0x17 => Key.I, 0x18 => Key.O, 0x19 => Key.P,
        0x1A => Key.LeftBracket,
        0x1B => Key.RightBracket,
        0x1C => Key.Enter,
        0x1D => Key.LeftControl,
        0x1E => Key.A, 0x1F => Key.S, 0x20 => Key.D, 0x21 => Key.F, 0x22 => Key.G,
        0x23 => Key.H, 0x24 => Key.J, 0x25 => Key.K, 0x26 => Key.L,
        0x27 => Key.Semicolon,
        0x28 => Key.Apostrophe,
        0x29 => Key.Grave,
        0x2A => Key.LeftShift,
        0x2B => Key.Backslash,
        0x2C => Key.Z, 0x2D => Key.X, 0x2E => Key.C, 0x2F => Key.V, 0x30 => Key.B,
        0x31 => Key.N, 0x32 => Key.M,
        0x33 => Key.Comma,
        0x34 => Key.Period,
        0x35 => Key.Slash,
        0x36 => Key.RightShift,
        0x37 => Key.KeypadAsterisk,
        0x38 => Key.LeftAlt,
        0x39 => Key.Space,
        0x3A => Key.CapsLock,
        >= 0x3B and <= 0x44 => (Key)((int)Key.F1 + code - 0x3B),
        0x45 => Key.NumLock,
        0x46 => Key.ScrollLock,
        0x47 => Key.Keypad7, 0x48 => Key.Keypad8, 0x49 => Key.Keypad9,
        0x4A => Key.KeypadMinus,
        0x4B => Key.Keypad4, 0x4C => Key.Keypad5, 0x4D => Key.Keypad6,
        0x4E => Key.KeypadPlus,
        0x4F => Key.Keypad1, 0x50 => Key.Keypad2, 0x51 => Key.Keypad3,
        0x52 => Key.Keypad0,
        0x53 => Key.KeypadPeriod,
        0x56 => Key.NonUsBackslash,
        0x57 => Key.F11,
        0x58 => Key.F12,
        _ => Key.None,
    };

    /// <summary>The key an extended scan code (after 0xE0, less its release bit) is for. The shifts some keys wrap themselves in (E0 2A, E0 36) are no key's.</summary>
    private static Key ExtendedKey(int code) => code switch
    {
        0x1C => Key.KeypadEnter,
        0x1D => Key.RightControl,
        0x35 => Key.KeypadSlash,
        0x37 => Key.PrintScreen,
        0x38 => Key.RightAlt,
        0x47 => Key.Home,
        0x48 => Key.Up,
        0x49 => Key.PageUp,
        0x4B => Key.Left,
        0x4D => Key.Right,
        0x4F => Key.End,
        0x50 => Key.Down,
        0x51 => Key.PageDown,
        0x52 => Key.Insert,
        0x53 => Key.Delete,
        0x5B => Key.LeftMeta,
        0x5C => Key.RightMeta,
        0x5D => Key.Menu,
        _ => Key.None,
    };
}

/// <summary>Drives the PS/2 keyboard the firmware describes (ACPI's PNP0303 and the like): its resources are the data port, the status port, and its IRQ.</summary>
[Driver(Architecture.X86_64)]
internal sealed class Ps2KeyboardDriver : Driver
{
    private Ps2Keyboard _keyboard;

    public override string Name => "ps2-keyboard";

    public override DeviceMatch[] Matches { get; } = [AcpiId.Pnp(0x0303), AcpiId.Pnp(0x030B), AcpiId.Pnp(0x0320)];

    public override Task StartAsync(Device device)
    {
        if (_keyboard != null)
            throw new InvalidOperationException("there's only one PS/2 keyboard, and it's started already");
        IoPortResource data = null, status = null;
        IrqResource irq = null;
        foreach (var resource in device.Resources)
        {
            if (resource is IoPortResource io)
            {
                if (data == null)
                    data = io;
                else
                    status ??= io;
            }
            else if (resource is IrqResource i)
            {
                irq ??= i;
            }
        }
        if (data == null || status == null || irq == null)
            throw new InvalidOperationException("its resources aren't two I/O ports and an IRQ");
        var keyboard = new Ps2Keyboard(data.Start, status.Start);
        keyboard.Start(irq.Pin, irq.Configuration);
        _keyboard = keyboard;
        InputDevices.Add(device, keyboard);
        return Task.CompletedTask;
    }
}
