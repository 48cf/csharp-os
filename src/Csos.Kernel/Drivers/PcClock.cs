using System;
using System.Threading;
using Csos.Hardware;
using Csos.Hardware.X64;
using Csos.Kernel.Interrupts;
using Csos.Kernel.Startup;
using Csos.Kernel.Tasks;
using Csos.Kernel.Traps;
using static Csos.Hardware.Architecture;

namespace Csos.Kernel.Drivers;

/// <summary>
/// The PC's clock: the time-stamp counter, and each processor's local APIC timer, counting down
/// to the next deadline, both their rates measured against the PIT (8253/8254), which is
/// stopped once it has been. Until the clock starts, busy waits read port 0x80 (the POST code port, which
/// nothing decodes): each read takes about a microsecond.
/// </summary>
internal static unsafe class PcClock
{
    /// <summary>The local APIC timer's vector.</summary>
    public const int ApicTimerVector = 0x30;

    private const int PitFrequency = 1193182;
    private const int PitIrq = 0;
    // How often the PIT interrupts, while measuring.
    private const int PitTicksPerSecond = 100;

    private static ulong s_pitTicks;
    private static ulong s_counterRate;

    // The local APIC timer's ticks per second (with the divider).
    private static ulong s_apicTimerRate;

    /// <summary>Starts the clock, and enables interrupts (measuring needs the PIT's).</summary>
    [StartupTask(X86_64), Requires<InterruptControllersReady>, Requires<SchedulerReady>, Provides<ClockReady>]
    public static void Start()
    {
        if (!Arch.IsX86_64)
            return;
        Clock.SetStall(&Stall);
        StartPit();
        var (pin, configuration) = IsaIrqs.Get(PitIrq);
        pin.Configure(configuration);
        Cpu.EnableInterrupts();

        // Measure the time-stamp counter, and the APIC timer counting down, over 10 PIT ticks (a tenth of a second).
        Func<IrqResult> countTick = () =>
        {
            s_pitTicks++;
            return IrqResult.Handled;
        };
        var measuring = pin.Subscribe("pit (measuring the clock)", countTick);
        if (!PitInterruptArrives())
        {
            // Some machines (QEMU's microvm) wire the PIT where PCs do, without saying so.
            measuring.Dispose();
            pin = IsaIrqs.Unstated(PitIrq);
            if (pin == null)
                Panic.Halt("timer: the PIT's interrupt doesn't come");
            pin.Configure(new IrqConfiguration(TriggerMode.Edge, Polarity.High));
            measuring = pin.Subscribe("pit (measuring the clock)", countTick);
            if (!PitInterruptArrives())
                Panic.Halt($"timer: the PIT's interrupt doesn't come, where the firmware says or on {pin.Name}");
            Log.WriteLine($"csos: timer: the PIT interrupts on {pin.Name}, which the firmware doesn't say");
        }
        WaitForPitTicks(1);
        ulong counterStart = SystemRegisters.ReadTimestampCounter();
        Lapic.StartCountdown(uint.MaxValue);
        WaitForPitTicks(10);
        s_counterRate = (SystemRegisters.ReadTimestampCounter() - counterStart) * PitTicksPerSecond / 10;
        s_apicTimerRate = (ulong)(uint.MaxValue - Lapic.CurrentCount) * PitTicksPerSecond / 10;
        measuring.Dispose();
        StopPit();
        Idt.Register(ApicTimerVector, frame =>
        {
            Clock.OnTimer();
            Lapic.EndOfInterrupt();
        });
        Lapic.InitializeOneShot(ApicTimerVector);
        Clock.Start(&ReadCounter, s_counterRate, &SetApicTimer);
    }

    /// <summary>On another processor, as it starts: its local APIC's timer, set for nothing yet (counting at the rate the boot processor measured).</summary>
    public static void StartProcessor() => Lapic.InitializeOneShot(ApicTimerVector);

    private static ulong ReadCounter() => SystemRegisters.ReadTimestampCounter();

    /// <summary>Sets this processor's APIC timer to count down to the time-stamp counter's value: at most a second ahead (then it fires early, and is set again).</summary>
    private static void SetApicTimer(ulong deadline)
    {
        if (deadline == ulong.MaxValue)
        {
            Lapic.StartOneShot(0);
            return;
        }
        ulong now = SystemRegisters.ReadTimestampCounter();
        ulong counts = deadline > now ? Math.Min(deadline - now, s_counterRate) : 0;
        ulong ticks = counts * s_apicTimerRate / s_counterRate;
        Lapic.StartOneShot((uint)Math.Clamp(ticks, 1UL, uint.MaxValue));
    }

    private static void Stall(uint microseconds)
    {
        if (!Arch.IsX86_64)
            return;
        for (uint i = 0; i < microseconds; i++)
            Port.In8(0x80);
    }

    /// <summary>Has the PIT's channel 0 interrupt PitTicksPerSecond times a second (mode 2, a rate generator).</summary>
    private static void StartPit()
    {
        int divisor = PitFrequency / PitTicksPerSecond;
        Port.Out8(0x43, 0x34);
        Port.Out8(0x40, (byte)divisor);
        Port.Out8(0x40, (byte)(divisor >> 8));
    }

    /// <summary>Stops the PIT's channel 0 interrupting (but once more): mode 0, which counts down once, from the most it can.</summary>
    private static void StopPit()
    {
        Port.Out8(0x43, 0x30);
        Port.Out8(0x40, 0);
        Port.Out8(0x40, 0);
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
