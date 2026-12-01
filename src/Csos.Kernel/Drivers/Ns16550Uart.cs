using System;
using System.Threading.Tasks;
using Csos.Fdt;
using Csos.Hardware;
using Csos.Kernel.Acpi;
using Csos.Kernel.Devices;
using Csos.Kernel.Fdt;

namespace Csos.Kernel.Drivers;

/// <summary>
/// A 16550-compatible UART, whose registers the transport reaches: x86-64's COM ports, or a
/// memory-mapped one, on any architecture. Its registers, and transmitting by polling them:
/// Ns16550Port drives it with interrupts.
/// </summary>
internal readonly struct Ns16550Uart(Ns16550Transport transport)
{
    /// <summary>The clock of a PC's COM ports (and what a device tree means when it gives none): 115200 baud at a divisor of 1.</summary>
    public const uint PcClock = 1_843_200;

    /// <summary>The bytes its transmit FIFO holds, once it's on (a 16550A's).</summary>
    public const int FifoSize = 16;

    private const int Data = 0, InterruptEnable = 1, InterruptIdentification = 2, FifoControl = 2, LineControl = 3,
        ModemControl = 4, LineStatus = 5, ModemStatus = 6, Scratch = 7;

    // Line status: a received byte waits in Data; the transmit holding register (or FIFO) is empty.
    private const byte DataReady = 0x01, TransmitterEmpty = 0x20;

    // Interrupt enable: when a byte's received (or the receive FIFO's timed out), when the
    // transmitter's empty, on a receive error.
    private const byte ReceivedInterrupt = 0x01, TransmitterEmptyInterrupt = 0x02, LineStatusInterrupt = 0x04;

    // Interrupt identification: none is pending; the FIFOs are on (both bits); and what's pending, in bits 3:1.
    private const byte NonePending = 0x01, FifosOn = 0xC0, PendingMask = 0x0F, ModemStatusPending = 0x00;

    // Modem control: OUT2, which a PC's COM port gates its interrupt line with.
    private const byte Out2 = 0x08;

    public Ns16550Transport Transport { get; } = transport;

    /// <summary>
    /// Whether a UART answers there: what's written to its scratch register reads back (on the
    /// 16550, and the 16450 before it).
    /// </summary>
    public bool Probe() => ScratchHolds(0x5A) && ScratchHolds(0xA5);

    private bool ScratchHolds(byte value)
    {
        Transport.Write(Scratch, value);
        return Transport.Read(Scratch) == value;
    }

    /// <summary>Sets it up for the baud rate, from its clock: 8 data bits, no parity, 1 stop bit; FIFOs on; no interrupts.</summary>
    public void Configure(uint clock = PcClock, uint baud = 115200)
    {
        uint divisor = clock / (16 * baud);
        if (divisor == 0)
            divisor = 1;
        Transport.Write(InterruptEnable, 0x00);
        Transport.Write(LineControl, 0x80);              // the next two writes set the divisor
        Transport.Write(Data, (byte)divisor);
        Transport.Write(InterruptEnable, (byte)(divisor >> 8));
        Transport.Write(LineControl, 0x03);              // 8N1
        Transport.Write(FifoControl, 0xC7);              // enable and clear the FIFOs
        Transport.Write(ModemControl, 0x03);             // DTR and RTS
    }

    /// <summary>Whether its FIFOs are on (whoever set it up), so the transmitter takes FifoSize bytes at a time once it's empty.</summary>
    public bool HasFifos => (Transport.Read(InterruptIdentification) & FifosOn) == FifosOn;

    /// <summary>
    /// Has it interrupt when a byte's received or there's a receive error, and, if transmit,
    /// when the transmitter's empty; and lets its interrupt out (OUT2).
    /// </summary>
    public void EnableInterrupts(bool transmit)
    {
        Transport.Write(ModemControl, (byte)(Transport.Read(ModemControl) | Out2));
        Transport.Write(InterruptEnable, (byte)(ReceivedInterrupt | LineStatusInterrupt | (transmit ? TransmitterEmptyInterrupt : 0)));
    }

    /// <summary>
    /// Whether it has an interrupt pending (reading which acknowledges a transmitter-empty one).
    /// A modem status change, which nothing here wants, is acknowledged too.
    /// </summary>
    public bool TakeInterrupt()
    {
        byte identification = Transport.Read(InterruptIdentification);
        if ((identification & NonePending) != 0)
            return false;
        if ((identification & PendingMask) == ModemStatusPending)
            Transport.Read(ModemStatus);
        return true;
    }

    /// <summary>The next byte received, if one's waiting. (Reading the line status acknowledges a receive error.)</summary>
    public bool TryReceive(out byte value)
    {
        bool ready = (Transport.Read(LineStatus) & DataReady) != 0;
        value = ready ? Transport.Read(Data) : (byte)0;
        return ready;
    }

    /// <summary>Whether the transmitter's empty: it takes a byte (FifoSize, with its FIFOs on).</summary>
    public bool CanTransmit => (Transport.Read(LineStatus) & TransmitterEmpty) != 0;

    /// <summary>Hands the transmitter the byte, without waiting: check CanTransmit first.</summary>
    public void Send(byte value) => Transport.Write(Data, value);

    /// <summary>Sends the character (a newline as CR LF), once there's room for it.</summary>
    public void Transmit(char c)
    {
        if (c == '\n')
            Transmit('\r');
        while (!CanTransmit)
            Cpu.Pause();
        Send((byte)c);
    }

    public override string ToString() => $"16550 at {Transport}";
}

/// <summary>
/// The 16550 the log goes to, if it goes to one: polled until its driver starts it, then through
/// its port, whose interrupts send what's written.
/// </summary>
internal static unsafe class Ns16550Console
{
    private static Ns16550Uart s_uart;
    private static bool s_started;

    /// <summary>The port, once its driver's started it (it reads what's typed at the console); null until then.</summary>
    public static Ns16550Port Port { get; private set; }

    /// <summary>The UART the log goes to; check IsAt first.</summary>
    public static Ns16550Uart Uart => s_uart;

    /// <summary>Logs to the UART, as it's set up, polling it.</summary>
    public static void Start(Ns16550Uart uart)
    {
        s_uart = uart;
        s_started = true;
        Log.SetConsole(&Transmit);
    }

    /// <summary>Logs through the port (the console's UART, driven), from now on.</summary>
    public static void Attach(Ns16550Port port)
    {
        Port = port;
        Log.SetConsole(&TransmitThroughPort, &Flush);
    }

    /// <summary>Whether the log goes to the 16550 at the I/O port (memoryMapped false) or physical address.</summary>
    public static bool IsAt(bool memoryMapped, ulong address) => s_started && s_uart.Transport.IsAt(memoryMapped, address);

    private static void Transmit(char c) => s_uart.Transmit(c);

    private static void TransmitThroughPort(char c)
    {
        if (c == '\n')
            Port.Write((byte)'\r');
        Port.Write((byte)c);
    }

    private static void Flush() => Port.Flush();
}

/// <summary>
/// Drives the 16550s the firmware describes: ACPI's PNP0501 at I/O ports or memory, a device
/// tree's ns16550a at memory (with its reg-shift, reg-io-width and clock-frequency). The one the
/// log goes to is left set up as it is; any other is checked for, and set up for 115200 baud. If
/// the log has no console yet (on x86-64, where it starts out with only the debug port), COM1
/// (or a memory-mapped one) becomes it. Each is then a port, interrupting on its IRQ.
/// </summary>
[Driver]
internal sealed class Ns16550Driver : Driver
{
    private const ushort Com1 = 0x3F8;
    public override string Name => "ns16550";

    public override DeviceMatch[] Matches { get; } = [AcpiId.Pnp(0x0501), new FdtCompatible("ns16550a"), new FdtCompatible("ns16550")];

    public override Task StartAsync(Device device)
    {
        IoPortResource ports = null;
        MemoryResource memory = null;
        IrqResource irq = null;
        foreach (var resource in device.Resources)
        {
            if (resource is IoPortResource io && !io.Window)
                ports ??= io;
            else if (resource is MemoryResource m && !m.Window)
                memory ??= m;
            else if (resource is IrqResource i)
                irq ??= i;
        }
        bool memoryMapped = ports == null || !Arch.IsX86_64;
        ulong address = memoryMapped ? memory?.Start ?? throw new InvalidOperationException("it has no registers") : ports.Start;

        bool console = Ns16550Console.IsAt(memoryMapped, address);
        Ns16550Uart uart;
        if (console)
        {
            uart = Ns16550Console.Uart;
        }
        else
        {
            var node = (device as FdtDevice)?.Node;
            uart = new Ns16550Uart(memoryMapped ? MapRegisters(address, node) : Ns16550Transport.IoPorts(ports.Start));
            if (!uart.Probe())
                throw new InvalidOperationException($"no UART answers at {uart.Transport}");
            uart.Configure(node?.Property("clock-frequency")?.AsU32() ?? Ns16550Uart.PcClock);
            // Without a device tree's /chosen to say, a PC's console is COM1.
            if (!Log.HasConsole && (memoryMapped || address == Com1))
            {
                Ns16550Console.Start(uart);
                console = true;
            }
        }

        // Without an interrupt, the console stays polled, and nothing's received.
        if (irq == null)
            return Task.CompletedTask;
        var port = new Ns16550Port(uart, irq);
        if (console)
            Ns16550Console.Attach(port);
        return Task.CompletedTask;
    }

    /// <summary>Maps the memory-mapped registers at the physical address, laid out as the device tree node (if there's one) says.</summary>
    public static Ns16550Transport MapRegisters(ulong physical, FdtNode node) =>
        Ns16550Transport.MemoryMapped(physical, (int)(node?.Property("reg-shift")?.AsU32() ?? 0), (int)(node?.Property("reg-io-width")?.AsU32() ?? 1));
}
