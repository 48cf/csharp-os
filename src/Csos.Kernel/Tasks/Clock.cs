using Csos.Kernel.Processors;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Csos.Hardware;
using Csos.Kernel.Threading;

namespace Csos.Kernel.Tasks;

/// <summary>
/// The kernel's time: a tick Frequency times a second, which the clock source (a timer, in its
/// interrupt) calls Tick for; the delays that complete on the event loop once enough ticks have
/// passed; and busy waits, by whatever the clock source says can measure them.
/// </summary>
internal static unsafe class Clock
{
    public const int Frequency = 100;

    private static ulong s_ticks;
    private static delegate*<uint, void> s_stall;

    // The delays waiting, soonest first; the tick their first one is due on (ulong.MaxValue: none),
    // which Tick checks; and the signal it raises then. Only the event loop touches the list.
    private static List<PendingDelay> s_delays;
    private static ulong s_nextDeadline = ulong.MaxValue;
    private static InterruptSignal s_delaysDue;

    /// <summary>How many ticks there have been since the clock started.</summary>
    public static ulong Ticks => Volatile.Read(ref s_ticks);

    /// <summary>Milliseconds since the clock started.</summary>
    public static ulong Milliseconds => Ticks * 1000 / Frequency;

    /// <summary>
    /// A tick has passed: the clock source calls this, in its interrupt, on every processor
    /// whose timer it runs. Only the boot processor's counts time; each processor's counts
    /// down its scheduler's slice.
    /// </summary>
    public static void Tick()
    {
        if (Processor.Current is not { Id: > 0 })
        {
            s_ticks++;
            if (s_ticks >= Volatile.Read(ref s_nextDeadline))
                s_delaysDue?.Raise();
        }
        Scheduler.Tick();
    }

    /// <summary>Has Stall wait by the function, which waits busily for its microseconds (the clock source gives it).</summary>
    public static void SetStall(delegate*<uint, void> stall) => s_stall = stall;

    /// <summary>Waits busily for the microseconds; throws if nothing can measure them yet.</summary>
    public static void Stall(uint microseconds)
    {
        if (s_stall == null)
            throw new InvalidOperationException("there's no clock to stall by yet");
        s_stall(microseconds);
    }

    /// <summary>Waits (halting between interrupts) for the number of ticks. Interrupts must be enabled.</summary>
    public static void Sleep(ulong ticks)
    {
        ulong end = Ticks + ticks;
        while (Ticks < end)
            Cpu.Halt();
    }

    /// <summary>
    /// A task that completes after (at least) the milliseconds, rounded up to whole ticks; or is
    /// canceled when the token is. Needs the event loop.
    /// </summary>
    public static Task Delay(int milliseconds, CancellationToken cancellationToken = default)
    {
        if (milliseconds < 0)
            throw new ArgumentOutOfRangeException(nameof(milliseconds));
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
        Volatile.Write(ref s_nextDeadline, s_delays.Count == 0 ? ulong.MaxValue : s_delays[0].Deadline);
}
