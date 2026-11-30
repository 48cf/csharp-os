using Csos.Hardware;
using Csos.Hardware.Arm64;
using Csos.Kernel.Interrupts;
using Csos.Kernel.Tasks;

namespace Csos.Kernel.Drivers;

/// <summary>
/// AArch64's clock: the generic timer's virtual counter, at the rate CNTFRQ_EL0 says, and each
/// processor's virtual timer (at EL2, under VHE, the EL2 virtual timer's registers are what it
/// reaches), set to fire once the counter reaches its compare value; disabled, its
/// level-triggered interrupt ends, until it's set again.
/// </summary>
internal static unsafe class ArmTimerClock
{
    private const ulong Enable = 1, InterruptStatus = 4;

    /// <summary>Whether the timer's registers are the EL2 virtual timer's (so its interrupt is that one's, not the EL1 virtual timer's).</summary>
    public static bool AtEl2 => SystemRegisters.ReadCurrentEl() == 2;

    /// <summary>Starts the clock, with the timer's interrupt on the pin, and enables interrupts.</summary>
    public static void Start(IrqPin pin, IrqConfiguration configuration)
    {
        GenericTimer.WriteVirtualControl(0);
        pin.Configure(configuration);
        pin.Subscribe("generic timer", () =>
        {
            // It's fired (else the interrupt was another's, sharing the line).
            if ((GenericTimer.ReadVirtualControl() & InterruptStatus) == 0)
                return IrqResult.NotMine;
            GenericTimer.WriteVirtualControl(0);
            Clock.OnTimer();
            return IrqResult.Handled;
        });
        Clock.Start(&ReadCount, GenericTimer.ReadFrequency(), &SetTimer);
        Cpu.EnableInterrupts();
    }

    /// <summary>On another processor, as it starts: its timer, set for nothing yet (its interrupt, a PPI, is enabled with its redistributor).</summary>
    public static void StartProcessor() => GenericTimer.WriteVirtualControl(0);

    private static ulong ReadCount() => GenericTimer.ReadVirtualCount();

    private static void SetTimer(ulong deadline)
    {
        if (deadline == ulong.MaxValue)
        {
            GenericTimer.WriteVirtualControl(0);
            return;
        }
        GenericTimer.WriteVirtualCompare(deadline);
        GenericTimer.WriteVirtualControl(Enable);
    }
}
