using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Csos.Kernel.Threading;

namespace Csos.Kernel.Tasks;

/// <summary>
/// The kernel's time, read from a counter that counts up at a fixed <see cref="Frequency"/>, and
/// each processor's timer, which interrupts once the counter reaches a deadline (it's tickless:
/// a processor's timer is only set for what's next on it, and an idle one's may never fire);
/// the delays that complete on the main event loop once their time has come; and busy waits.
/// </summary>
/// <remarks>
/// The clock source (a driver) gives the counter, the frequency, and how to set this processor's
/// timer, and calls <see cref="OnTimer"/> in the timer's interrupt. The scheduler decides when
/// each processor's timer is set for: a time slice's end, and, on the boot processor (the
/// timekeeper), the soonest sleeping thread's or delay's.
/// </remarks>
internal static unsafe class Clock
{
    private static delegate*<ulong> s_read;
    private static delegate*<ulong, void> s_setTimer;
    private static ulong s_frequency;
    private static ulong s_start;
    private static delegate*<uint, void> s_stall;

    // The delays waiting, soonest first; when their first one is due (ulong.MaxValue: none, or
    // they're being completed), which the timekeeper's timer is set for; and the signal raised
    // then. Only the main event loop touches the list.
    private static List<PendingDelay> s_delays;
    private static ulong s_nextDelay = ulong.MaxValue;
    private static InterruptSignal s_delaysDue;

    /// <summary>The counter's rate, in counts a second (0 until the clock starts).</summary>
    public static ulong Frequency => s_frequency;

    /// <summary>Whether there's a clock: the counter counts, and timers fire.</summary>
    public static bool Started => s_read != null;

    /// <summary>The counter: how many counts there have been since the clock started (0 until it does).</summary>
    public static ulong Now => s_read == null ? 0 : s_read() - s_start;

    /// <summary>Milliseconds since the clock started.</summary>
    public static ulong Milliseconds => ToUnits(Now, 1000);

    /// <summary>When the soonest delay is due (in counts), for the timekeeper's timer; ulong.MaxValue if none.</summary>
    internal static ulong NextDelay => Volatile.Read(ref s_nextDelay);

    /// <summary>How many counts the milliseconds are (rounded up).</summary>
    public static ulong FromMilliseconds(ulong milliseconds) =>
        milliseconds / 1000 * s_frequency + (milliseconds % 1000 * s_frequency + 999) / 1000;

    /// <summary>The counts, in units of which there are as many a second (1000: milliseconds), rounded down; without overflowing.</summary>
    public static ulong ToUnits(ulong counts, ulong unitsPerSecond) =>
        s_frequency == 0 ? 0 : counts / s_frequency * unitsPerSecond + counts % s_frequency * unitsPerSecond / s_frequency;

    /// <summary>
    /// The clock source starts the clock: the counter (read by the function) counts at the
    /// frequency, and the other function sets this processor's timer to interrupt once the
    /// counter reaches a value (ulong.MaxValue: not at all; one already past: at once), its
    /// interrupt calling <see cref="OnTimer"/>. Sets the boot processor's timer.
    /// </summary>
    public static void Start(delegate*<ulong> read, ulong frequency, delegate*<ulong, void> setTimer)
    {
        if (frequency == 0)
            Panic.Halt("clock: the counter doesn't count");
        s_frequency = frequency;
        s_setTimer = setTimer;
        s_start = read();
        s_read = read; // last: Started says the rest is set
        Scheduler.StartTimer();
    }

    /// <summary>The scheduler's: sets this processor's timer for the time (in counts; ulong.MaxValue: never).</summary>
    internal static void SetTimer(ulong deadline) => s_setTimer(deadline == ulong.MaxValue ? deadline : deadline + s_start);

    /// <summary>
    /// The timer fired: the clock source calls this in its interrupt, once its timer stopped
    /// asking for it. Completes the delays due (on the timekeeper), and has the scheduler wake
    /// the threads whose time has come and end the slice that's up, then set the timer again.
    /// A clock source whose timer can't be set (that ticks) calls this on every tick.
    /// </summary>
    public static void OnTimer()
    {
        ulong now = Now;
        ulong next = Volatile.Read(ref s_nextDelay);
        // Cleared first, so the timekeeper's timer isn't set for what's past; the loop sets it
        // again once it's completed them.
        if (next <= now && Scheduler.IsTimekeeper && Interlocked.CompareExchange(ref s_nextDelay, ulong.MaxValue, next) == next)
            s_delaysDue.Raise();
        Scheduler.OnTimer(now);
    }

    /// <summary>Has Stall wait by the function, until the clock starts: it waits busily for its microseconds (the clock source gives it).</summary>
    public static void SetStall(delegate*<uint, void> stall) => s_stall = stall;

    /// <summary>Waits busily for the microseconds (watching the counter, once there's a clock); throws if nothing can measure them yet.</summary>
    public static void Stall(uint microseconds)
    {
        if (Started)
        {
            ulong end = Now + (microseconds * s_frequency + 999_999) / 1_000_000;
            while (Now < end)
                Csos.Hardware.Cpu.Pause();
            return;
        }
        if (s_stall == null)
            throw new InvalidOperationException("there's no clock to stall by yet");
        s_stall(microseconds);
    }

    /// <summary>
    /// A task that completes after (at least) the milliseconds; or is canceled when the token is.
    /// On the main event loop, which the delays belong to.
    /// </summary>
    public static Task Delay(int milliseconds, CancellationToken cancellationToken = default)
    {
        if (milliseconds < 0)
            throw new ArgumentOutOfRangeException(nameof(milliseconds));
        if (EventLoop.Main is not { IsCurrent: true })
            throw new InvalidOperationException("delays are the main event loop's: start one there with TaskWaiting.RunOnLoop");
        if (cancellationToken.IsCancellationRequested)
            return Task.FromCanceled(cancellationToken);
        if (milliseconds == 0)
            return Task.CompletedTask;
        if (s_delays == null)
        {
            s_delays = new List<PendingDelay>();
            s_delaysDue = new InterruptSignal(EventLoop.Main, CompleteDueDelays);
        }

        var delay = new PendingDelay(Now + FromMilliseconds((ulong)milliseconds));
        int index = 0;
        while (index < s_delays.Count && s_delays[index].Deadline <= delay.Deadline)
            index++;
        s_delays.Insert(index, delay);
        UpdateNextDelay();
        if (cancellationToken.CanBeCanceled)
        {
            delay.Cancellation = cancellationToken.Register(() =>
            {
                s_delays.Remove(delay);
                UpdateNextDelay();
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
        ulong now = Now;
        while (s_delays.Count > 0 && s_delays[0].Deadline <= now)
        {
            var delay = s_delays[0];
            s_delays.RemoveAt(0);
            delay.Cancellation.Dispose();
            delay.Source.TrySetResult();
        }
        UpdateNextDelay();
    }

    /// <summary>On the event loop: the soonest delay may have changed, so the timekeeper's timer may need setting sooner.</summary>
    private static void UpdateNextDelay()
    {
        ulong next = s_delays.Count == 0 ? ulong.MaxValue : s_delays[0].Deadline;
        if (Interlocked.Exchange(ref s_nextDelay, next) != next)
            Scheduler.TimekeeperDeadlineChanged();
    }
}
