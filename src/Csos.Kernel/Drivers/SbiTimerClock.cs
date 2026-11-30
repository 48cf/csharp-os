using Csos.Hardware;
using Csos.Hardware.RiscV;
using Csos.Kernel.Interrupts;
using Csos.Kernel.Tasks;

namespace Csos.Kernel.Drivers;

/// <summary>
/// RISC-V's clock: the time CSR, counting at the timebase frequency, and each hart's timer
/// interrupt, which the SBI's set_timer has come once time reaches a value; setting it again
/// (for never, until there's something next) clears the interrupt.
/// </summary>
internal static unsafe class SbiTimerClock
{
    /// <summary>Starts the clock, with time counting at the frequency (in Hz), and enables interrupts.</summary>
    public static void Start(RiscVLocalInterrupts hart, ulong timebaseFrequency)
    {
        var pin = hart.Pin(RiscVLocalInterrupts.TimerCause);
        Supervisor.SetTimer(ulong.MaxValue);
        pin.Configure(new IrqConfiguration(TriggerMode.Level, Polarity.High));
        pin.Subscribe("sbi timer", () =>
        {
            Supervisor.SetTimer(ulong.MaxValue);
            Clock.OnTimer();
            return IrqResult.Handled;
        });
        Clock.Start(&ReadTime, timebaseFrequency, &SetTimer);
        Cpu.EnableInterrupts();
    }

    /// <summary>On another hart, as it starts: its timer, set for nothing yet, its interrupt enabled.</summary>
    public static void StartProcessor()
    {
        Supervisor.SetTimer(ulong.MaxValue);
        Supervisor.EnableInterrupts(1UL << RiscVLocalInterrupts.TimerCause);
    }

    private static ulong ReadTime() => Supervisor.ReadTime();

    private static void SetTimer(ulong deadline) => Supervisor.SetTimer(deadline);
}
