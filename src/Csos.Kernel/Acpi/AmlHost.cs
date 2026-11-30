using System.Threading;
using Csos.Acpi;
using Csos.Hardware;
using Csos.Hardware.Arm64;
using Csos.Hardware.X64;
using Csos.Kernel.Drivers;
using Csos.Kernel.Memory;
using Csos.Kernel.Pci;

namespace Csos.Kernel.Acpi;

/// <summary>
/// The machine, for the AML interpreter: memory through the direct map (mapped uncached as AML
/// first touches it), I/O ports, PCI configuration space through ECAM (or the legacy 0xCF8
/// ports, for segment 0, without an MCFG), and the timer.
/// </summary>
internal sealed unsafe class AmlHost : IAcpiHost
{
    public ulong ReadMemory(ulong address, int width)
    {
        byte* p = (byte*)KernelAddressSpace.MapPhysical(address, (ulong)width, CacheMode.Uncached);
        return width switch
        {
            1 => Volatile.Read(ref *p),
            2 => Volatile.Read(ref *(ushort*)p),
            4 => Volatile.Read(ref *(uint*)p),
            _ => Volatile.Read(ref *(ulong*)p),
        };
    }

    public void WriteMemory(ulong address, int width, ulong value)
    {
        byte* p = (byte*)KernelAddressSpace.MapPhysical(address, (ulong)width, CacheMode.Uncached);
        switch (width)
        {
            case 1: Volatile.Write(ref *p, (byte)value); break;
            case 2: Volatile.Write(ref *(ushort*)p, (ushort)value); break;
            case 4: Volatile.Write(ref *(uint*)p, (uint)value); break;
            default: Volatile.Write(ref *(ulong*)p, value); break;
        }
    }

    /// <summary>An I/O port (on x86-64; elsewhere there's no port space, and AML that uses one fails).</summary>
    public ulong ReadIo(ushort port, int width)
    {
        if (!Arch.IsX86_64)
            throw new AmlException($"I/O port 0x{port:x}: there's no I/O port space on this architecture");
        return width switch
        {
            1 => Port.In8(port),
            2 => Port.In16(port),
            _ => Port.In32(port),
        };
    }

    public void WriteIo(ushort port, int width, ulong value)
    {
        if (!Arch.IsX86_64)
            throw new AmlException($"I/O port 0x{port:x}: there's no I/O port space on this architecture");
        switch (width)
        {
            case 1: Port.Out8(port, (byte)value); break;
            case 2: Port.Out16(port, (ushort)value); break;
            default: Port.Out32(port, (uint)value); break;
        }
    }

    public ulong ReadPciConfig(PciLocation function, ushort offset, int width)
    {
        byte* config = Ecam(function);
        if (config != null)
        {
            return width switch
            {
                1 => ConfigSpace.Read8(config, offset),
                2 => ConfigSpace.Read16(config, offset),
                _ => ConfigSpace.Read32(config, offset),
            };
        }
        if (!Arch.IsX86_64 || !SelectLegacy(function, offset))
            return ulong.MaxValue >> (64 - 8 * width);
        ushort data = (ushort)(0xCFC + (offset & 3));
        return width switch
        {
            1 => Port.In8(data),
            2 => Port.In16(data),
            _ => Port.In32(data),
        };
    }

    public void WritePciConfig(PciLocation function, ushort offset, int width, ulong value)
    {
        byte* config = Ecam(function);
        if (config != null)
        {
            switch (width)
            {
                case 1: ConfigSpace.Write8(config, offset, (byte)value); break;
                case 2: ConfigSpace.Write16(config, offset, (ushort)value); break;
                default: ConfigSpace.Write32(config, offset, (uint)value); break;
            }
            return;
        }
        if (!Arch.IsX86_64 || !SelectLegacy(function, offset))
            return;
        ushort data = (ushort)(0xCFC + (offset & 3));
        switch (width)
        {
            case 1: Port.Out8(data, (byte)value); break;
            case 2: Port.Out16(data, (ushort)value); break;
            default: Port.Out32(data, (uint)value); break;
        }
    }

    /// <summary>The function's ECAM configuration space; null if no ECAM region has its bus.</summary>
    private static byte* Ecam(PciLocation function)
    {
        foreach (var region in Mcfg.Regions)
        {
            if (region.Segment == function.Segment && region.Contains(function.Bus))
                return region.Function(function.Bus, function.Device, function.Function);
        }
        return null;
    }

    /// <summary>Points x86's legacy configuration mechanism (ports 0xCF8 and 0xCFC) at the register; false if it can't reach it.</summary>
    private static bool SelectLegacy(PciLocation function, ushort offset)
    {
        if (function.Segment != 0 || offset >= 256)
            return false;
        Port.Out32(0xCF8, 0x8000_0000u | (uint)function.Bus << 16 | (uint)function.Device << 11 | (uint)function.Function << 8 | (uint)(offset & 0xFC));
        return true;
    }

    /// <summary>
    /// Waits busily: on x86-64, each read of port 0x80 (the POST code port, which nothing decodes)
    /// takes about a microsecond; on AArch64, the generic timer's counter says when it's been long enough.
    /// </summary>
    public void Stall(uint microseconds)
    {
        if (Arch.IsX86_64)
        {
            for (uint i = 0; i < microseconds; i++)
                Port.In8(0x80);
            return;
        }
        ulong frequency = GenericTimer.ReadFrequency();
        ulong end = GenericTimer.ReadVirtualCount() + (frequency * microseconds + 999_999) / 1_000_000;
        while (GenericTimer.ReadVirtualCount() < end)
            Cpu.Pause();
    }

    /// <summary>Waits for the timer to tick past the time, halting between ticks.</summary>
    public void Sleep(uint milliseconds)
    {
        ulong end = Drivers.Timer.Ticks + ((ulong)milliseconds * Drivers.Timer.Frequency + 999) / 1000 + 1;
        while (Drivers.Timer.Ticks < end)
            Cpu.Halt();
    }

    public ulong Timer => Drivers.Timer.Ticks * (10_000_000 / Drivers.Timer.Frequency);

    public void Log(string message) => Serial.WriteLine("csos: " + message);

    public void Notify(AcpiNode node, ulong value) => Serial.WriteLine($"csos: acpi: notify {node.Path}, 0x{value:x}");
}
