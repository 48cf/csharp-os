using System.Threading;
using Csos.Kernel.Memory;
using Csos.Kernel.Processors;
using Csos.Kernel.Threading;

namespace Csos.Kernel.Interrupts;

/// <summary>
/// An I/O APIC: it takes some of the machine's interrupt lines, and sends each to a processor's
/// local APIC as a vector, as its redirection table says. Each input is an IRQ pin.
/// </summary>
internal sealed unsafe class IoApic
{
    private const int VersionRegister = 1;
    private const uint Masked = 1 << 16, ActiveLow = 1 << 13, LevelTriggered = 1 << 15, RemoteIrr = 1 << 14;

    private readonly byte* _registers;
    // Guards the window the registers are reached through, which pins on different processors use at once.
    private readonly SpinLock _lock = new("ioapic");

    /// <summary>Starts the I/O APIC with the ID whose registers are at the address: every input masked until it's configured.</summary>
    public IoApic(byte id, ulong address)
    {
        Id = id;
        _registers = (byte*)KernelAddressSpace.MapPhysical(address, 4096, CacheMode.Uncached);
        int count = (int)((Read(VersionRegister) >> 16) & 0xFF) + 1;
        Pins = new Pin[count];
        for (int i = 0; i < count; i++)
        {
            Write(0x10 + i * 2, Masked); // masked until configured
            Pins[i] = new Pin(this, i);
        }
    }

    public byte Id { get; }
    public Pin[] Pins { get; }

    /// <summary>
    /// An I/O APIC input: sent to its target processor's local APIC, on a vector of its own there.
    /// </summary>
    /// <remarks>
    /// A level-triggered input's Remote IRR is set while its interrupt is being handled, and
    /// cleared by the local APIC's end of interrupt, broadcast with the vector: one rerouted to a
    /// new vector meanwhile would keep it set, and never interrupt again. So it's rerouted to the
    /// same vector if that's free on its new target, and otherwise the first end of interrupt
    /// after clears Remote IRR itself (switching the input to edge-triggered and back clears it).
    /// </remarks>
    public sealed class Pin(IoApic chip, int index) : IrqPin($"ioapic{chip.Id}:{index}")
    {
        private int _vector = -1;
        private uint _flags;
        private bool _vectorChanged;

        protected override void Program(TriggerMode trigger, Polarity polarity) =>
            _flags = (trigger == TriggerMode.Level ? LevelTriggered : 0) | (polarity == Polarity.Low ? ActiveLow : 0);

        protected override void Route(Processor target)
        {
            int vector = IrqVectors.Allocate(this, target, preferred: _vector);
            _vectorChanged |= _vector >= 0 && vector != _vector;
            _vector = vector;
            chip.Write(0x11 + index * 2, (uint)target.HardwareId << 24);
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

        protected override void EndOfInterrupt()
        {
            Lapic.EndOfInterrupt();
            if (_vectorChanged)
            {
                _vectorChanged = false;
                if ((_flags & LevelTriggered) != 0 && (chip.Read(0x10 + index * 2) & RemoteIrr) != 0)
                {
                    chip.Write(0x10 + index * 2, (uint)_vector | (_flags & ~LevelTriggered) | Masked);
                    WriteEntry(IsMasked);
                }
            }
        }

        private void WriteEntry(bool masked)
        {
            if (_vector >= 0)
                chip.Write(0x10 + index * 2, (uint)_vector | _flags | (masked ? Masked : 0));
        }
    }

    // The registers are read and written through a window: select one at offset 0, then access it at 0x10.
    private uint Read(int register)
    {
        using var _ = _lock.LockDisablingInterrupts();
        Volatile.Write(ref *(uint*)_registers, (uint)register);
        return Volatile.Read(ref *(uint*)(_registers + 0x10));
    }

    private void Write(int register, uint value)
    {
        using var _ = _lock.LockDisablingInterrupts();
        Volatile.Write(ref *(uint*)_registers, (uint)register);
        Volatile.Write(ref *(uint*)(_registers + 0x10), value);
    }
}
