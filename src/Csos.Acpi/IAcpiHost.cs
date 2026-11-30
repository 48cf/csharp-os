using System;

namespace Csos.Acpi;

/// <summary>
/// What the AML interpreter needs from the machine (or from a test): accesses to address
/// spaces, time, and somewhere to say things. Widths are in bytes: 1, 2, 4 or 8.
/// </summary>
public interface IAcpiHost
{
    ulong ReadMemory(ulong address, int width);
    void WriteMemory(ulong address, int width, ulong value);
    ulong ReadIo(ushort port, int width);
    void WriteIo(ushort port, int width, ulong value);
    ulong ReadPciConfig(PciLocation function, ushort offset, int width);
    void WritePciConfig(PciLocation function, ushort offset, int width, ulong value);

    /// <summary>Waits at least that long, busily (Stall).</summary>
    void Stall(uint microseconds);
    /// <summary>Waits at least that long (Sleep). There's one thread, so this may wait busily too.</summary>
    void Sleep(uint milliseconds);
    /// <summary>A monotonic clock, in 100 ns units (Timer).</summary>
    ulong Timer { get; }

    /// <summary>AML stored to the Debug object, or did something worth a mention.</summary>
    void Log(string message);
    /// <summary>AML notified the node's driver of something (Notify): 0x80 and up are device-specific; below are ACPI's (bus check, device check, ...).</summary>
    void Notify(AcpiNode node, ulong value);
}

/// <summary>AML that can't be loaded or run: malformed, or doing something the interpreter doesn't support.</summary>
public class AmlException : Exception
{
    public AmlException(string message) : base(message) { }
}
