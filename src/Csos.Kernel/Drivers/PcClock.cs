using System;
using System.Threading;
using Csos.Hardware;
using Csos.Hardware.X64;
using Csos.Kernel.Interrupts;
using Csos.Kernel.Tasks;
using Csos.Kernel.Traps;

namespace Csos.Kernel.Drivers;

/// <summary>
/// The PC's clock: with APICs, the local APIC's timer, whose rate (the bus clock's) is measured
/// against the PIT (8253/8254) first; otherwise the PIT itself, on ISA IRQ 0. Busy waits read
/// port 0x80 (the POST code port, which nothing decodes): each read takes about a microsecond.
/// </summary>
internal static unsafe class PcClock
{
    /// <summary>The local APIC timer's vector.</summary>
    public const int ApicTimerVector = 0x30;

    private const int PitFrequency = 1193182;
    private const int PitIrq = 0;

    private static ulong s_pitTicks;

    /// <summary>The local APIC timer's ticks per second (with the divider), or 0 if it isn't the clock.</summary>
    public static ulong ApicTimerRate { get; private set; }

    /// <summary>Starts the clock, and enables interrupts (measuring the APIC timer needs the PIT's).</summary>
    public static void Start()
    {
        if (!Arch.IsX86_64)
            return;
        Clock.SetStall(&Stall);
        StartPit();
        var (pin, configuration) = IsaIrqs.Get(PitIrq);
        pin.Configure(configuration);
        Cpu.EnableInterrupts();
        if (!Lapic.Enabled)
        {
            // The PIT is the clock.
            pin.Subscribe("pit", () =>
            {
                Clock.Tick();
                return IrqResult.Handled;
            });
            return;
        }

        // Count the APIC timer down over 10 PIT ticks (a tenth of a second).
        Func<IrqResult> countTick = () =>
        {
            s_pitTicks++;
            return IrqResult.Handled;
        };
        var measuring = pin.Subscribe("pit (measuring the local APIC timer)", countTick);
        if (!PitInterruptArrives())
        {
            // Some machines (QEMU's microvm) wire the PIT where PCs do, without saying so.
            measuring.Dispose();
            pin = IsaIrqs.Unstated(PitIrq);
            if (pin == null)
                Panic.Halt("timer: the PIT's interrupt doesn't come");
            pin.Configure(new IrqConfiguration(TriggerMode.Edge, Polarity.High));
            measuring = pin.Subscribe("pit (measuring the local APIC timer)", countTick);
            if (!PitInterruptArrives())
                Panic.Halt($"timer: the PIT's interrupt doesn't come, where the firmware says or on {pin.Name}");
            Log.WriteLine($"csos: timer: the PIT interrupts on {pin.Name}, which the firmware doesn't say");
        }
        WaitForPitTicks(1);
        Lapic.StartCountdown(uint.MaxValue);
        WaitForPitTicks(10);
        measuring.Dispose();
        uint elapsed = uint.MaxValue - Lapic.CurrentCount;

        ApicTimerRate = (ulong)elapsed * Clock.Frequency / 10;
        Idt.Register(ApicTimerVector, frame =>
        {
            Clock.Tick();
            Lapic.EndOfInterrupt();
        });
        Lapic.StartPeriodic(ApicTimerVector, (uint)(ApicTimerRate / Clock.Frequency));
    }

    /// <summary>On another processor, as it starts: its local APIC's timer ticks too (at the rate the boot processor measured).</summary>
    public static void StartProcessor()
    {
        if (ApicTimerRate != 0)
            Lapic.StartPeriodic(ApicTimerVector, (uint)(ApicTimerRate / Clock.Frequency));
    }

    private static void Stall(uint microseconds)
    {
        if (!Arch.IsX86_64)
            return;
        for (uint i = 0; i < microseconds; i++)
            Port.In8(0x80);
    }

    /// <summary>Has the PIT's channel 0 interrupt Clock.Frequency times a second (mode 2, a rate generator).</summary>
    private static void StartPit()
    {
        int divisor = PitFrequency / Clock.Frequency;
        Port.Out8(0x43, 0x34);
        Port.Out8(0x40, (byte)divisor);
        Port.Out8(0x40, (byte)(divisor >> 8));
    }

    /// <summary>
    /// Whether the PIT's interrupt comes within five of its periods (50 ms), measured by its own
    /// counter, which reloads every period whether or not the interrupt gets anywhere.
    /// </summary>
    private static bool PitInterruptArrives()
    {
        ulong start = Volatile.Read(ref s_pitTicks);
        ushort last = ReadPitCount();
        int reloads = 0;
        // Bounded too, in case the PIT doesn't count at all.
        for (long i = 0; reloads < 5 && i < 100_000_000; i++)
        {
            if (Volatile.Read(ref s_pitTicks) != start)
                return true;
            ushort now = ReadPitCount();
            if (now > last)
                reloads++;
            last = now;
        }
        return Volatile.Read(ref s_pitTicks) != start;
    }

    /// <summary>Channel 0's count (latched, then read low byte first): it counts down, and reloads every period.</summary>
    private static ushort ReadPitCount()
    {
        Port.Out8(0x43, 0x00);
        byte low = Port.In8(0x40);
        byte high = Port.In8(0x40);
        return (ushort)(low | high << 8);
    }

    private static void WaitForPitTicks(ulong count)
    {
        ulong end = Volatile.Read(ref s_pitTicks) + count;
        while (Volatile.Read(ref s_pitTicks) < end)
            Cpu.Halt();
    }
}
