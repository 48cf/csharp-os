using Csos.Hardware.X64;

namespace Csos.Kernel.Drivers;

/// <summary>
/// The PS/2 controller (an 8042, or what emulates one): a data port, and a status and command
/// port, which the keyboard (its first port) and the mouse (its second, "aux" port) share. A
/// byte from the mouse has the status's bit 5 set.
/// </summary>
internal static class Ps2Controller
{
    // Status bits.
    public const byte OutputFull = 1 << 0, InputFull = 1 << 1, FromAux = 1 << 5;

    // Controller commands.
    private const byte ReadConfiguration = 0x20, WriteConfiguration = 0x60, EnableAux = 0xA8, WriteToAux = 0xD4;
    // Configuration byte bits.
    private const byte AuxInterrupt = 1 << 1, AuxClockDisabled = 1 << 5;

    /// <summary>How many times a wait reads the status port before giving up: each read is about a microsecond.</summary>
    private const int Patience = 200_000;

    /// <summary>Its ports: the usual ones, unless the keyboard's ACPI device said others.</summary>
    public static ushort DataPort { get; set; } = 0x60;
    public static ushort StatusPort { get; set; } = 0x64;

    public static byte Status => Port.In8(StatusPort);

    /// <summary>Sends a command to the controller.</summary>
    public static bool Command(byte command)
    {
        if (!WaitToWrite())
            return false;
        Port.Out8(StatusPort, command);
        return true;
    }

    /// <summary>
    /// Sends a byte to the mouse and waits for its acknowledgement (0xFA): false if it doesn't
    /// come. Interrupts should be off, or the mouse's handler not yet subscribed: the answer is
    /// read here.
    /// </summary>
    public static bool WriteAux(byte value)
    {
        if (!Command(WriteToAux) || !WaitToWrite())
            return false;
        Port.Out8(DataPort, value);
        return ReadAux(out byte answer) && answer == 0xFA;
    }

    /// <summary>The next byte from the mouse; bytes from the keyboard meanwhile are dropped. False if none comes.</summary>
    public static bool ReadAux(out byte value)
    {
        for (int i = 0; i < Patience; i++)
        {
            byte status = Status;
            if ((status & OutputFull) == 0)
                continue;
            value = Port.In8(DataPort);
            if ((status & FromAux) != 0)
                return true;
        }
        value = 0;
        return false;
    }

    /// <summary>Enables the aux port, and its interrupt (IRQ 12), in the controller.</summary>
    public static bool EnableAuxPort(bool interrupt)
    {
        if (!Command(EnableAux) || !Command(ReadConfiguration) || !WaitToRead())
            return false;
        byte configuration = Port.In8(DataPort);
        configuration = (byte)(configuration & ~AuxClockDisabled);
        if (interrupt)
            configuration |= AuxInterrupt;
        if (!Command(WriteConfiguration) || !WaitToWrite())
            return false;
        Port.Out8(DataPort, configuration);
        return true;
    }

    private static bool WaitToWrite()
    {
        for (int i = 0; i < Patience; i++)
        {
            if ((Status & InputFull) == 0)
                return true;
        }
        return false;
    }

    private static bool WaitToRead()
    {
        for (int i = 0; i < Patience; i++)
        {
            if ((Status & OutputFull) != 0)
                return true;
        }
        return false;
    }
}
