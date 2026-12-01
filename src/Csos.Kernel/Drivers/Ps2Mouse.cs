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
/// The PS/2 mouse, on the controller's aux port: its interrupt handler puts each packet
/// together (3 bytes, or 4 with a wheel), and reports how far it moved.
/// </summary>
internal sealed class Ps2Mouse : InputDevice
{
    // Mouse commands.
    private const byte SetDefaults = 0xF6, EnableReporting = 0xF4, SetSampleRate = 0xF3, GetId = 0xF2;

    // The packet being put together.
    private readonly byte[] _packet = new byte[4];
    private int _received, _packetSize = 3;
    private IrqSubscription _subscription;

    public override string Description => HasWheel ? "PS/2 mouse, with a wheel" : "PS/2 mouse";

    /// <summary>Whether it has a wheel (it said it was an IntelliMouse).</summary>
    public bool HasWheel => _packetSize == 4;

    /// <summary>
    /// Starts it, interrupting on the pin: sets its defaults, asks for a wheel (an IntelliMouse
    /// says ID 3 after the sample rates 200, 100, 80), and has it report. Throws if it doesn't answer.
    /// </summary>
    public void Start(IrqPin pin, IrqConfiguration configuration)
    {
        // The answers (the mouse's, and the controller's configuration byte, which isn't the
        // mouse's: the keyboard's handler would take it) are read here, so no handler may run
        // meanwhile. The pin is ready before the controller's interrupt for the mouse is on, so
        // its first byte isn't lost (the controller sends no more until it's read).
        using (InterruptState.Disable())
        {
            if (!Ps2Controller.EnableAuxPort(interrupt: false))
                throw new InvalidOperationException("the PS/2 controller didn't enable its aux port");
            if (!Ps2Controller.WriteAux(SetDefaults))
                throw new InvalidOperationException("no mouse answers on the aux port");
            if (Ps2Controller.WriteAux(SetSampleRate) && Ps2Controller.WriteAux(200)
                && Ps2Controller.WriteAux(SetSampleRate) && Ps2Controller.WriteAux(100)
                && Ps2Controller.WriteAux(SetSampleRate) && Ps2Controller.WriteAux(80)
                && Ps2Controller.WriteAux(GetId) && Ps2Controller.ReadAux(out byte id) && id == 3)
            {
                _packetSize = 4;
            }
            if (!Ps2Controller.WriteAux(EnableReporting))
                throw new InvalidOperationException("the mouse didn't start reporting");
            _received = 0;
            pin.Configure(configuration);
            _subscription = pin.Subscribe("ps2-mouse", OnInterrupt);
            if (!Ps2Controller.EnableAuxPort(interrupt: true))
                throw new InvalidOperationException("the PS/2 controller didn't enable the mouse's interrupt");
        }
    }

    /// <summary>
    /// In the interrupt (so it mustn't allocate): one byte of a packet. The first byte always
    /// has bit 3 set: a byte without it where a packet should start is skipped, to get back in step.
    /// </summary>
    private IrqResult OnInterrupt()
    {
        byte status = Port.In8(Ps2Controller.StatusPort);
        if ((status & (Ps2Controller.OutputFull | Ps2Controller.FromAux)) != (Ps2Controller.OutputFull | Ps2Controller.FromAux))
            return IrqResult.NotMine;
        byte value = Port.In8(Ps2Controller.DataPort);
        if (_received == 0 && (value & 0x08) == 0)
            return IrqResult.Handled;
        _packet[_received++] = value;
        if (_received < _packetSize)
            return IrqResult.Handled;
        _received = 0;

        // Flags: buttons (bits 0-2), the movements' sign bits (4, 5), overflow (6, 7).
        byte flags = _packet[0];
        if ((flags & 0xC0) != 0)
            return IrqResult.Handled;
        int dx = _packet[1] - ((flags & 0x10) != 0 ? 256 : 0);
        int dy = _packet[2] - ((flags & 0x20) != 0 ? 256 : 0);
        // The wheel: a 4-bit signed number.
        int wheel = _packetSize == 4 ? ((_packet[3] & 0x0F) ^ 0x08) - 0x08 : 0;
        // The mouse counts up as up; a screen, down.
        ReportRelative(dx, -dy, wheel, (PointerButtons)(flags & 7));
        return IrqResult.Handled;
    }
}

/// <summary>Drives the PS/2 mouse the firmware describes (ACPI's PNP0F13 and the like): its resources are its IRQ (its ports are the controller's, which the keyboard's device lists).</summary>
[Driver(Architecture.X86_64)]
internal sealed class Ps2MouseDriver : Driver
{
    private Ps2Mouse _mouse;

    public override string Name => "ps2-mouse";

    public override DeviceMatch[] Matches { get; } =
        [AcpiId.Pnp(0x0F13), AcpiId.Pnp(0x0F03), AcpiId.Pnp(0x0F0B), AcpiId.Pnp(0x0F0E), AcpiId.Pnp(0x0F12)];

    public override Task StartAsync(Device device)
    {
        if (_mouse != null)
            throw new InvalidOperationException("there's only one PS/2 mouse, and it's started already");
        IrqResource irq = null;
        foreach (var resource in device.Resources)
        {
            if (resource is IrqResource i)
            {
                irq = i;
                break;
            }
        }
        if (irq == null)
            throw new InvalidOperationException("its resources have no IRQ");
        var mouse = new Ps2Mouse();
        mouse.Start(irq.Pin, irq.Configuration);
        _mouse = mouse;
        InputDevices.Add(device, mouse);
        return Task.CompletedTask;
    }
}
