using System;
using System.Threading.Tasks;
using Csos.Fdt;
using Csos.Hardware;
using Csos.Kernel.Devices;
using Csos.Kernel.Fdt;

namespace Csos.Kernel.Drivers;

/// <summary>
/// A 16550-compatible UART, whose registers the transport reaches: x86-64's COM ports, or a
/// memory-mapped one, on any architecture. It only transmits, polling.
/// </summary>
internal readonly struct Ns16550Uart(Ns16550Transport transport)
{
    /// <summary>The clock of a PC's COM ports (and what a device tree means when it gives none): 115200 baud at a divisor of 1.</summary>
    public const uint PcClock = 1_843_200;

    private const int Data = 0, InterruptEnable = 1, FifoControl = 2, LineControl = 3, ModemControl = 4, LineStatus = 5, Scratch = 7;
    private const byte TransmitterEmpty = 0x20;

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

    /// <summary>Sends the character (a newline as CR LF), once there's room for it.</summary>
    public void Transmit(char c)
    {
        if (c == '\n')
            Transmit('\r');
        while ((Transport.Read(LineStatus) & TransmitterEmpty) == 0)
            Cpu.Pause();
        Transport.Write(Data, (byte)c);
    }

    public override string ToString() => $"16550 at {Transport}";
}

/// <summary>The 16550 the log goes to, if it goes to one.</summary>
internal static unsafe class Ns16550Console
{
    private static Ns16550Uart s_uart;
    private static bool s_started;

    /// <summary>Logs to the UART, as it's set up.</summary>
    public static void Start(Ns16550Uart uart)
    {
        s_uart = uart;
        s_started = true;
        Log.SetConsole(&Transmit);
    }

    /// <summary>Whether the log goes to the 16550 at the I/O port (memoryMapped false) or physical address.</summary>
    public static bool IsAt(bool memoryMapped, ulong address) => s_started && s_uart.Transport.IsAt(memoryMapped, address);

    private static void Transmit(char c) => s_uart.Transmit(c);
}

/// <summary>
/// Drives the 16550s the firmware describes: ACPI's PNP0501 at I/O ports or memory, a device
/// tree's ns16550a at memory (with its reg-shift, reg-io-width and clock-frequency). The one the
/// log goes to is left as it is; any other is checked for, and set up for 115200 baud. If the
/// log has no console yet (on x86-64, where it starts out with only the debug port), COM1 (or
/// a memory-mapped one) becomes it.
/// </summary>
internal sealed class Ns16550Driver : Driver
{
    private const ushort Com1 = 0x3F8;
    private static readonly string[] s_ids = ["PNP0501", "ns16550a", "ns16550"];

    public override string Name => "ns16550";

    public override bool Matches(Device device) => device.HasAnyId(s_ids);

    public override Task StartAsync(Device device)
    {
        IoPortResource ports = null;
        MemoryResource memory = null;
        foreach (var resource in device.Resources)
        {
            if (resource is IoPortResource io && !io.Window)
                ports ??= io;
            else if (resource is MemoryResource m && !m.Window)
                memory ??= m;
        }
        bool memoryMapped = ports == null || !Arch.IsX86_64;
        ulong address = memoryMapped ? memory?.Start ?? throw new InvalidOperationException("it has no registers") : ports.Start;
        if (Ns16550Console.IsAt(memoryMapped, address))
            return Task.CompletedTask;

        var node = (device as FdtDevice)?.Node;
        var uart = new Ns16550Uart(memoryMapped ? MapRegisters(address, node) : Ns16550Transport.IoPorts(ports.Start));
        if (!uart.Probe())
            throw new InvalidOperationException($"no UART answers at {uart.Transport}");
        uart.Configure(node?.Property("clock-frequency")?.AsU32() ?? Ns16550Uart.PcClock);
        // Without a device tree's /chosen to say, a PC's console is COM1.
        if (!Log.HasConsole && (memoryMapped || address == Com1))
            Ns16550Console.Start(uart);
        return Task.CompletedTask;
    }

    /// <summary>Maps the memory-mapped registers at the physical address, laid out as the device tree node (if there's one) says.</summary>
    public static Ns16550Transport MapRegisters(ulong physical, FdtNode node) =>
        Ns16550Transport.MemoryMapped(physical, (int)(node?.Property("reg-shift")?.AsU32() ?? 0), (int)(node?.Property("reg-io-width")?.AsU32() ?? 1));
}
