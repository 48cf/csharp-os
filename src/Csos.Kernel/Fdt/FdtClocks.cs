using Csos.Fdt;
using Csos.Hardware;
using Csos.Kernel.Drivers;
using Csos.Kernel.Interrupts;
using Csos.Kernel.Startup;
using static Csos.Hardware.Architecture;

namespace Csos.Kernel.Fdt;

/// <summary>Starts the clock with what the device tree says about it.</summary>
internal static class FdtClocks
{
    /// <summary>Starts the clock the device tree describes: AArch64's generic timer, or RISC-V's SBI timer on the boot hart.</summary>
    [StartupTask(AArch64, RiscV64), Requires<InterruptControllersReady>, Requires<SchedulerReady>, Provides<ClockReady>]
    public static void Start()
    {
        if (Arch.IsRiscV64)
            StartRiscV(FdtDevices.Tree, RiscVLocalInterrupts.Boot);
        else
            StartArm(FdtDevices.Tree);
    }

    /// <summary>
    /// AArch64's generic timer, on the interrupt the arm,armv8-timer node gives the virtual timer:
    /// its third; or, at EL2 under VHE, the EL2 virtual timer's, its fifth.
    /// </summary>
    public static void StartArm(FlattenedDeviceTree tree)
    {
        FdtNode node = null;
        foreach (var candidate in tree.AllNodes())
        {
            if (candidate.IsCompatible("arm,armv8-timer") && candidate.IsEnabled)
            {
                node = candidate;
                break;
            }
        }
        if (node == null)
            Panic.Halt("timer: no arm,armv8-timer in the device tree");
        var interrupts = FdtInterrupts.Of(node);
        int index = ArmTimerClock.AtEl2 ? 4 : 2;
        if (interrupts.Length <= index)
            Panic.Halt("timer: the device tree doesn't say what the virtual timer's interrupt is");
        var (pin, configuration) = FdtDevices.Resolve(interrupts[index]);
        ArmTimerClock.Start(pin, configuration);
    }

    /// <summary>RISC-V's SBI timer, on the hart's timer interrupt, with time counting at /cpus' timebase-frequency (or a cpu node's).</summary>
    public static void StartRiscV(FlattenedDeviceTree tree, RiscVLocalInterrupts hart)
    {
        var cpus = tree.Root.Child("cpus");
        var frequency = cpus?.Property("timebase-frequency");
        if (cpus != null)
        {
            foreach (var cpu in cpus.Children)
                frequency ??= cpu.Property("timebase-frequency");
        }
        if (frequency == null)
            Panic.Halt("timer: the device tree doesn't say /cpus' timebase-frequency");
        ulong hz = frequency.Value.Length == 8 ? frequency.AsCells()[1] | (ulong)frequency.AsCells()[0] << 32 : frequency.AsU32();
        if (hz == 0)
            Panic.Halt("timer: the device tree says time doesn't count");
        SbiTimerClock.Start(hart, hz);
    }
}
