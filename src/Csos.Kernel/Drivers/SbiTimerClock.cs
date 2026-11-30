using Csos.Hardware;
using Csos.Hardware.RiscV;
using Csos.Kernel.Interrupts;
using Csos.Kernel.Tasks;

namespace Csos.Kernel.Drivers;

/// <summary>
/// RISC-V's clock: the SBI's timer (set_timer), firing every tick, on the hart's timer interrupt,
/// with the time CSR counting at the timebase frequency. Its next deadline goes a tick further
/// each time (so ticks don't drift however late the handler is), which also clears its
/// interrupt. Busy waits watch time.
/// </summary>
internal static unsafe class SbiTimerClock
{
    private static ulong s_frequency;
    private static ulong s_countsPerTick;
    // Each hart's timer's next deadline.
    [ProcessorStatic] private static ulong s_nextCompare;

    /// <summary>Starts the clock, with time counting at the frequency (in Hz), and enables interrupts.</summary>
    public static void Start(RiscVLocalInterrupts hart, ulong timebaseFrequency)
    {
        s_frequency = timebaseFrequency;
        Clock.SetStall(&Stall);
        s_countsPerTick = s_frequency / Clock.Frequency;
        var pin = hart.Pin(RiscVLocalInterrupts.TimerCause);
        s_nextCompare = Supervisor.ReadTime() + s_countsPerTick;
        Supervisor.SetTimer(s_nextCompare);
        pin.Configure(new IrqConfiguration(TriggerMode.Level, Polarity.High));
        pin.Subscribe("sbi timer", () =>
        {
            s_nextCompare += s_countsPerTick;
            ulong now = Supervisor.ReadTime();
            if (s_nextCompare <= now)
                s_nextCompare = now + s_countsPerTick; // far behind: skip the ticks missed
            Supervisor.SetTimer(s_nextCompare);
            Clock.Tick();
            return IrqResult.Handled;
        });
        Cpu.EnableInterrupts();
    }

    /// <summary>On another hart, as it starts: its timer ticks too.</summary>
    public static void StartProcessor()
    {
        s_nextCompare = Supervisor.ReadTime() + s_countsPerTick;
        Supervisor.SetTimer(s_nextCompare);
        Supervisor.EnableInterrupts(1UL << RiscVLocalInterrupts.TimerCause);
    }

    private static void Stall(uint microseconds)
    {
        ulong end = Supervisor.ReadTime() + (s_frequency * microseconds + 999_999) / 1_000_000;
        while (Supervisor.ReadTime() < end)
            Cpu.Pause();
    }
}
