using Csos.Hardware.X64;
using Csos.Kernel.Interrupts;

namespace Csos.Kernel.Drivers;

/// <summary>
/// The kernel's clock: an interrupt Frequency times a second. With APICs it's the local APIC's
/// timer, whose rate (the bus clock's) is measured against the PIT first; otherwise the PIT
/// (8253/8254) itself, on ISA IRQ 0.
/// </summary>
internal static unsafe class Timer
{
    public const int Frequency = 100;
    /// <summary>The local APIC timer's vector.</summary>
    public const int ApicTimerVector = 0x30;

    private const int PitFrequency = 1193182;
    private const int PitIrq = 0;

    private static ulong s_ticks;
    private static ulong s_pitTicks;

    /// <summary>How many times the timer has interrupted since Initialize.</summary>
    public static ulong Ticks => System.Threading.Volatile.Read(ref s_ticks);

    /// <summary>Milliseconds since Initialize.</summary>
    public static ulong Milliseconds => Ticks * 1000 / Frequency;

    /// <summary>The local APIC timer's ticks per second (with the divider), or 0 if it isn't the clock.</summary>
    public static ulong ApicTimerRate { get; private set; }

    /// <summary>Starts the clock. Enables interrupts (measuring the APIC timer needs the PIT's).</summary>
    public static void Initialize()
    {
        StartPit();
        var (pin, configuration) = GlobalIrqs.Isa(PitIrq);
        pin.Configure(configuration);
        Cpu.EnableInterrupts();
        if (!InterruptControllers.UsingApic)
        {
            // The PIT is the clock.
            pin.Subscribe("pit", () =>
            {
                Tick();
                return IrqResult.Handled;
            });
            return;
        }

        // Count the APIC timer down over 10 PIT ticks (a tenth of a second).
        using (pin.Subscribe("pit (measuring the local APIC timer)", () =>
        {
            s_pitTicks++;
            return IrqResult.Handled;
        }))
        {
            WaitForPitTicks(1);
            Lapic.StartCountdown(uint.MaxValue);
            WaitForPitTicks(10);
        }
        uint elapsed = uint.MaxValue - Lapic.CurrentCount;

        ApicTimerRate = (ulong)elapsed * Frequency / 10;
        Idt.Register(ApicTimerVector, frame =>
        {
            Tick();
            Lapic.EndOfInterrupt();
        });
        Lapic.StartPeriodic(ApicTimerVector, (uint)(ApicTimerRate / Frequency));
    }

    private static void Tick() => s_ticks++;

    /// <summary>Has the PIT's channel 0 interrupt Frequency times a second (mode 2, a rate generator).</summary>
    private static void StartPit()
    {
        int divisor = PitFrequency / Frequency;
        Port.Out8(0x43, 0x34);
        Port.Out8(0x40, (byte)divisor);
        Port.Out8(0x40, (byte)(divisor >> 8));
    }

    private static void WaitForPitTicks(ulong count)
    {
        ulong end = System.Threading.Volatile.Read(ref s_pitTicks) + count;
        while (System.Threading.Volatile.Read(ref s_pitTicks) < end)
            Cpu.Halt();
    }

    /// <summary>Waits (halting between interrupts) for the number of ticks. Interrupts must be enabled.</summary>
    public static void Sleep(ulong ticks)
    {
        ulong end = Ticks + ticks;
        while (Ticks < end)
            Cpu.Halt();
    }
}
