using Csos.Hardware;
using Csos.Hardware.Arm64;
using Csos.Kernel.Interrupts;
using Csos.Kernel.Tasks;

namespace Csos.Kernel.Drivers;

/// <summary>
/// AArch64's clock: the generic timer's virtual timer (at EL2, under VHE, the EL2 virtual timer's
/// registers are what it reaches), firing every tick, its counter at the rate CNTFRQ_EL0 says.
/// Its compare value goes a tick further each time (so ticks don't drift however late the
/// handler is), which also ends its level-triggered interrupt. Busy waits watch the counter.
/// </summary>
internal static unsafe class ArmTimerClock
{
    private static ulong s_frequency;
    private static ulong s_countsPerTick;
    // Each processor's timer's next compare value.
    [ProcessorStatic] private static ulong s_nextCompare;

    /// <summary>Whether the timer's registers are the EL2 virtual timer's (so its interrupt is that one's, not the EL1 virtual timer's).</summary>
    public static bool AtEl2 => SystemRegisters.ReadCurrentEl() == 2;

    /// <summary>Starts the clock, with the timer's interrupt on the pin, and enables interrupts.</summary>
    public static void Start(IrqPin pin, IrqConfiguration configuration)
    {
        s_frequency = GenericTimer.ReadFrequency();
        if (s_frequency == 0)
            Panic.Halt("timer: CNTFRQ_EL0 says the counter doesn't count");
        Clock.SetStall(&Stall);
        s_countsPerTick = s_frequency / Clock.Frequency;
        GenericTimer.WriteVirtualControl(0);
        s_nextCompare = GenericTimer.ReadVirtualCount() + s_countsPerTick;
        GenericTimer.WriteVirtualCompare(s_nextCompare);
        pin.Configure(configuration);
        pin.Subscribe("generic timer", () =>
        {
            // ISTATUS: it's fired (else the interrupt was another's, sharing the line).
            if ((GenericTimer.ReadVirtualControl() & 4) == 0)
                return IrqResult.NotMine;
            s_nextCompare += s_countsPerTick;
            ulong now = GenericTimer.ReadVirtualCount();
            if (s_nextCompare <= now)
                s_nextCompare = now + s_countsPerTick; // far behind: skip the ticks missed
            GenericTimer.WriteVirtualCompare(s_nextCompare);
            Clock.Tick();
            return IrqResult.Handled;
        });
        GenericTimer.WriteVirtualControl(1); // enabled, its interrupt not masked
        Cpu.EnableInterrupts();
    }

    /// <summary>On another processor, as it starts: its timer ticks too (its interrupt, a PPI, is enabled with its redistributor).</summary>
    public static void StartProcessor()
    {
        GenericTimer.WriteVirtualControl(0);
        s_nextCompare = GenericTimer.ReadVirtualCount() + s_countsPerTick;
        GenericTimer.WriteVirtualCompare(s_nextCompare);
        GenericTimer.WriteVirtualControl(1);
    }

    private static void Stall(uint microseconds)
    {
        ulong end = GenericTimer.ReadVirtualCount() + (s_frequency * microseconds + 999_999) / 1_000_000;
        while (GenericTimer.ReadVirtualCount() < end)
            Cpu.Pause();
    }
}
