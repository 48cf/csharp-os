using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Csos.Fdt;
using Csos.Hardware;
using Csos.Hardware.Arm64;
using Csos.Hardware.RiscV;
using Csos.Hardware.X64;
using Csos.Kernel.Devices;
using Csos.Kernel.Fdt;
using Csos.Kernel.Interrupts;
using Csos.Kernel.Tasks;

namespace Csos.Kernel.Drivers;

/// <summary>
/// The kernel's clock: an interrupt Frequency times a second. On x86-64, with APICs it's the
/// local APIC's timer, whose rate (the bus clock's) is measured against the PIT first; otherwise
/// the PIT (8253/8254) itself, on ISA IRQ 0. On AArch64, it's the generic timer's virtual timer,
/// whose counter's rate CNTFRQ_EL0 says, on the interrupt the device tree's timer node gives it.
/// On RISC-V, it's the SBI's timer, on the hart's timer interrupt, counting at the device tree's
/// timebase-frequency.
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

    // The delays waiting, soonest first; the tick their first one is due on (ulong.MaxValue: none),
    // which the interrupt handler checks; and the signal it raises then. Only the event loop
    // touches the list.
    private static List<PendingDelay> s_delays;
    private static ulong s_nextDeadline;
    private static InterruptSignal s_delaysDue;

    /// <summary>How many times the timer has interrupted since Initialize.</summary>
    public static ulong Ticks => System.Threading.Volatile.Read(ref s_ticks);

    /// <summary>Milliseconds since Initialize.</summary>
    public static ulong Milliseconds => Ticks * 1000 / Frequency;

    /// <summary>The local APIC timer's ticks per second (with the divider), or 0 if it isn't the clock.</summary>
    public static ulong ApicTimerRate { get; private set; }

    /// <summary>The counter's rate, in Hz (AArch64's generic timer's, RISC-V's time CSR's), or 0 if it isn't the clock.</summary>
    public static ulong CounterFrequency { get; private set; }

    // The generic timer: its counts per tick, and the count of the next tick.
    private static ulong s_countsPerTick;
    private static ulong s_nextCompare;

    /// <summary>Starts the clock, and enables interrupts (on x86-64, measuring the APIC timer needs the PIT's).</summary>
    public static void Initialize()
    {
        s_nextDeadline = ulong.MaxValue;
        if (Arch.IsAArch64)
            StartGenericTimer();
        else if (Arch.IsRiscV64)
            StartRiscVTimer();
        else
            StartX64Timer();
    }

    /// <summary>The counter (AArch64's generic timer's virtual count, RISC-V's time), at CounterFrequency.</summary>
    private static ulong ReadCounter() => Arch.IsAArch64 ? GenericTimer.ReadVirtualCount() : Supervisor.ReadTime();

    /// <summary>
    /// Waits busily for the microseconds: on x86-64, each read of port 0x80 (the POST code port,
    /// which nothing decodes) takes about one; elsewhere, the counter says when it's been long
    /// enough (its rate is the hardware's, so this works before the clock starts).
    /// </summary>
    public static void Stall(uint microseconds)
    {
        if (Arch.IsX86_64)
        {
            for (uint i = 0; i < microseconds; i++)
                Port.In8(0x80);
            return;
        }
        ulong frequency = Arch.IsAArch64 ? GenericTimer.ReadFrequency() : TimebaseFrequency();
        ulong end = ReadCounter() + (frequency * microseconds + 999_999) / 1_000_000;
        while (ReadCounter() < end)
            Cpu.Pause();
    }

    /// <summary>
    /// The SBI timer, firing every tick: its next deadline goes a tick further each time (so ticks
    /// don't drift however late the handler is), which also clears its interrupt.
    /// </summary>
    private static void StartRiscVTimer()
    {
        CounterFrequency = TimebaseFrequency();
        if (CounterFrequency == 0)
            Panic.Halt("timer: the device tree doesn't say /cpus' timebase-frequency");
        s_countsPerTick = CounterFrequency / Frequency;
        var pin = RiscVLocalInterrupts.Boot.Pin(RiscVLocalInterrupts.TimerCause);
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
            Tick();
            return IrqResult.Handled;
        });
        Cpu.EnableInterrupts();
    }

    /// <summary>The rate RISC-V's time counts at: /cpus' timebase-frequency (or a cpu node's), in the device tree.</summary>
    private static ulong TimebaseFrequency()
    {
        var cpus = FdtDevices.Tree?.Root.Child("cpus");
        if (cpus == null)
            return 0;
        var frequency = cpus.Property("timebase-frequency");
        foreach (var cpu in cpus.Children)
            frequency ??= cpu.Property("timebase-frequency");
        return frequency == null ? 0 : frequency.Value.Length == 8 ? frequency.AsCells()[1] | (ulong)frequency.AsCells()[0] << 32 : frequency.AsU32();
    }

    private static void StartX64Timer()
    {
        StartPit();
        var (pin, configuration) = IsaIrqs.Get(PitIrq);
        pin.Configure(configuration);
        Cpu.EnableInterrupts();
        if (!Lapic.Enabled)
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
            Serial.WriteLine($"csos: timer: the PIT interrupts on {pin.Name}, which the firmware doesn't say");
        }
        WaitForPitTicks(1);
        Lapic.StartCountdown(uint.MaxValue);
        WaitForPitTicks(10);
        measuring.Dispose();
        uint elapsed = uint.MaxValue - Lapic.CurrentCount;

        ApicTimerRate = (ulong)elapsed * Frequency / 10;
        Idt.Register(ApicTimerVector, frame =>
        {
            Tick();
            Lapic.EndOfInterrupt();
        });
        Lapic.StartPeriodic(ApicTimerVector, (uint)(ApicTimerRate / Frequency));
    }

    /// <summary>
    /// The virtual timer, firing every tick: its compare value goes a tick further each time (so
    /// ticks don't drift however late the handler is), which also ends its level-triggered
    /// interrupt. Its interrupt is the device tree timer node's third (the virtual timer's); under
    /// VHE, at EL2, the timer registers are the EL2 virtual timer's, whose interrupt is the fifth.
    /// </summary>
    private static void StartGenericTimer()
    {
        var node = FindTimerNode();
        if (node == null)
            Panic.Halt("timer: no arm,armv8-timer in the device tree");
        var interrupts = FdtInterrupts.Of(node);
        int index = Csos.Hardware.Arm64.SystemRegisters.ReadCurrentEl() == 2 ? 4 : 2;
        if (interrupts.Length <= index)
            Panic.Halt("timer: the device tree doesn't say what the virtual timer's interrupt is");
        var (pin, configuration) = FdtDevices.Resolve(interrupts[index]);

        CounterFrequency = GenericTimer.ReadFrequency();
        if (CounterFrequency == 0)
            Panic.Halt("timer: CNTFRQ_EL0 says the counter doesn't count");
        s_countsPerTick = CounterFrequency / Frequency;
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
            Tick();
            return IrqResult.Handled;
        });
        GenericTimer.WriteVirtualControl(1); // enabled, its interrupt not masked
        Cpu.EnableInterrupts();
    }

    private static FdtNode FindTimerNode()
    {
        foreach (var node in FdtDevices.Tree.AllNodes())
        {
            if (node.IsCompatible("arm,armv8-timer") && node.IsEnabled)
                return node;
        }
        return null;
    }

    private static void Tick()
    {
        s_ticks++;
        if (s_ticks >= System.Threading.Volatile.Read(ref s_nextDeadline))
            s_delaysDue?.Raise();
    }

    /// <summary>
    /// A task that completes after (at least) the milliseconds, rounded up to whole ticks; or is
    /// canceled when the token is. Needs the event loop.
    /// </summary>
    public static Task Delay(int milliseconds, CancellationToken cancellationToken = default)
    {
        if (milliseconds < 0)
            throw new System.ArgumentOutOfRangeException(nameof(milliseconds));
        if (cancellationToken.IsCancellationRequested)
            return Task.FromCanceled(cancellationToken);
        if (milliseconds == 0)
            return Task.CompletedTask;
        if (s_delays == null)
        {
            s_delays = new List<PendingDelay>();
            s_delaysDue = new InterruptSignal(CompleteDueDelays);
        }

        // One more tick than it takes: the first one may be just about to happen.
        ulong ticks = ((ulong)milliseconds * Frequency + 999) / 1000 + 1;
        var delay = new PendingDelay(Ticks + ticks);
        int index = 0;
        while (index < s_delays.Count && s_delays[index].Deadline <= delay.Deadline)
            index++;
        s_delays.Insert(index, delay);
        UpdateNextDeadline();
        if (cancellationToken.CanBeCanceled)
        {
            delay.Cancellation = cancellationToken.Register(() =>
            {
                s_delays.Remove(delay);
                UpdateNextDeadline();
                delay.Source.TrySetCanceled(cancellationToken);
            });
        }
        return delay.Source.Task;
    }

    private sealed class PendingDelay(ulong deadline)
    {
        public readonly ulong Deadline = deadline;
        public readonly TaskCompletionSource Source = new();
        public CancellationTokenRegistration Cancellation;
    }

    /// <summary>On the event loop: completes the delays that are due.</summary>
    private static void CompleteDueDelays()
    {
        ulong now = Ticks;
        while (s_delays.Count > 0 && s_delays[0].Deadline <= now)
        {
            var delay = s_delays[0];
            s_delays.RemoveAt(0);
            delay.Cancellation.Dispose();
            delay.Source.TrySetResult();
        }
        UpdateNextDeadline();
    }

    private static void UpdateNextDeadline() =>
        System.Threading.Volatile.Write(ref s_nextDeadline, s_delays.Count == 0 ? ulong.MaxValue : s_delays[0].Deadline);

    /// <summary>Has the PIT's channel 0 interrupt Frequency times a second (mode 2, a rate generator).</summary>
    private static void StartPit()
    {
        int divisor = PitFrequency / Frequency;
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
        ulong start = System.Threading.Volatile.Read(ref s_pitTicks);
        ushort last = ReadPitCount();
        int reloads = 0;
        // Bounded too, in case the PIT doesn't count at all.
        for (long i = 0; reloads < 5 && i < 100_000_000; i++)
        {
            if (System.Threading.Volatile.Read(ref s_pitTicks) != start)
                return true;
            ushort now = ReadPitCount();
            if (now > last)
                reloads++;
            last = now;
        }
        return System.Threading.Volatile.Read(ref s_pitTicks) != start;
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
