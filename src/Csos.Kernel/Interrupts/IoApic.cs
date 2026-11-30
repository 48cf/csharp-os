using System.Threading;
using Csos.Kernel.Acpi;
using Csos.Kernel.Memory;

namespace Csos.Kernel.Interrupts;

/// <summary>
/// An I/O APIC: it takes some of the machine's interrupt lines (GSIs), and sends each to a
/// processor's local APIC as a vector, as its redirection table says. Each input is an IRQ pin.
/// </summary>
internal sealed unsafe class IoApic
{
    private const int VersionRegister = 1;
    private const uint Masked = 1 << 16, ActiveLow = 1 << 13, LevelTriggered = 1 << 15;

    private readonly byte* _registers;

    private IoApic(IoApicInfo info)
    {
        Id = info.Id;
        GsiBase = info.GsiBase;
        _registers = (byte*)KernelAddressSpace.MapPhysical(info.Address, 4096, CacheMode.Uncached);
        int count = (int)((Read(VersionRegister) >> 16) & 0xFF) + 1;
        Pins = new Pin[count];
        for (int i = 0; i < count; i++)
        {
            Write(0x10 + i * 2, Masked); // masked until configured
            Pins[i] = new Pin(this, i);
        }
    }

    public byte Id { get; }
    public uint GsiBase { get; }
    public Pin[] Pins { get; }

    /// <summary>Starts the MADT's I/O APICs, and registers their inputs as the GSIs they are.</summary>
    public static int StartAll()
    {
        int inputs = 0;
        foreach (var info in Madt.IoApics)
        {
            var chip = new IoApic(info);
            for (int i = 0; i < chip.Pins.Length; i++)
                GlobalIrqs.Register(chip.GsiBase + (uint)i, chip.Pins[i]);
            inputs += chip.Pins.Length;
        }
        return inputs;
    }

    /// <summary>An I/O APIC input: sent to the boot processor, on a vector of its own.</summary>
    public sealed class Pin(IoApic chip, int index) : IrqPin($"ioapic{chip.Id}:{index}")
    {
        private int _vector = -1;
        private uint _flags;

        protected override void Program(TriggerMode trigger, Polarity polarity)
        {
            _flags = (trigger == TriggerMode.Level ? LevelTriggered : 0) | (polarity == Polarity.Low ? ActiveLow : 0);
            if (_vector < 0)
                _vector = IrqVectors.Allocate(this);
            chip.Write(0x11 + index * 2, (uint)Lapic.ApicId << 24);
            WriteEntry(masked: true);
        }

        protected override void Mask()
        {
            WriteEntry(masked: true);
            // Read it back, so the mask has taken effect before the local APIC's end of interrupt
            // (which isn't serializing): otherwise the I/O APIC can still send it.
            chip.Read(0x10 + index * 2);
        }

        protected override void Unmask() => WriteEntry(masked: false);

        protected override void EndOfInterrupt() => Lapic.EndOfInterrupt();

        private void WriteEntry(bool masked)
        {
            if (_vector >= 0)
                chip.Write(0x10 + index * 2, (uint)_vector | _flags | (masked ? Masked : 0));
        }
    }

    // The registers are read and written through a window: select one at offset 0, then access it at 0x10.
    private uint Read(int register)
    {
        Volatile.Write(ref *(uint*)_registers, (uint)register);
        return Volatile.Read(ref *(uint*)(_registers + 0x10));
    }

    private void Write(int register, uint value)
    {
        Volatile.Write(ref *(uint*)_registers, (uint)register);
        Volatile.Write(ref *(uint*)(_registers + 0x10), value);
    }
}
