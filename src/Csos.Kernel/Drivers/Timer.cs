using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Csos.Hardware;
using Csos.Hardware.X64;
using Csos.Kernel.Interrupts;
using Csos.Kernel.Tasks;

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

    /// <summary>Starts the clock. Enables interrupts (measuring the APIC timer needs the PIT's).</summary>
    public static void Initialize()
    {
        s_nextDeadline = ulong.MaxValue;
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
        Func<IrqResult> countTick = () =>
        {
            s_pitTicks++;
            return IrqResult.Handled;
        };
        var measuring = pin.Subscribe("pit (measuring the local APIC timer)", countTick);
        if (!PitInterruptArrives())
        {
            // Some machines (QEMU's microvm) wire the PIT to I/O APIC pin 2, as PCs do, without
            // the MADT override that says so.
            measuring.Dispose();
            pin = GlobalIrqs.Get(2);
            pin.Configure(new IrqConfiguration(TriggerMode.Edge, Polarity.High));
            measuring = pin.Subscribe("pit (measuring the local APIC timer)", countTick);
            if (!PitInterruptArrives())
                Panic.Halt("timer: the PIT's interrupt doesn't come, on its GSI or on pin 2");
            Serial.WriteLine("csos: timer: the PIT interrupts on GSI 2, which the MADT doesn't say");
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
