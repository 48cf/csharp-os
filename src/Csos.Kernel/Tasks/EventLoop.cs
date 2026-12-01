using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Csos.Kernel.Startup;
using Csos.Kernel.Threading;

namespace Csos.Kernel.Tasks;

/// <summary>
/// Where the kernel's async code runs: one loop, on one thread (the boot thread, which runs it
/// at a high priority), that runs what's posted to it and what interrupts have signaled, and
/// blocks when there's nothing to do.
/// </summary>
/// <remarks>
/// <para>
/// Tasks aren't safe to touch from an interrupt handler, which can't allocate either. So a
/// driver's handler only raises an <see cref="InterruptSignal"/>, which wakes the loop, and the
/// loop runs the signal's callback, which completes the tasks waiting on the driver. Awaiting in
/// the kernel's code then works the way it does anywhere: the rest of the async method runs when
/// the task completes, on the loop.
/// </para>
/// <para>
/// Nor are tasks thread-safe: they, and the async code's state, belong to the loop's thread.
/// Other threads hand it work with Post, which is safe from any thread, and block on a task with
/// TaskWaiting.Wait.
/// </para>
/// </remarks>
internal static class EventLoop
{
    private static Context s_context;
    private static KernelThread s_thread;
    private static List<InterruptSignal> s_signals;
    // What's been posted, from any thread, but never an interrupt handler.
    private static List<(SendOrPostCallback Callback, object State)> s_posted;
    // Set when there's something to do: a signal raised, or something posted.
    private static ManualResetEvent s_work;
    // What guards the lists of signals and of what's been posted (never taken in an interrupt handler).
    private static SpinLock s_lock;

    /// <summary>Times the loop found nothing to do, and blocked.</summary>
    public static ulong Waits { get; private set; }

    /// <summary>Whether the running thread is the loop's.</summary>
    public static bool IsLoopThread => s_thread != null && KernelThread.Current == s_thread;

    /// <summary>Makes the running thread the loop's (the scheduler must be up), at a high priority: it runs the drivers' work.</summary>
    [StartupTask, Requires<SchedulerReady>, Provides<EventLoopReady>]
    public static void Initialize()
    {
        s_thread = KernelThread.Current;
        s_thread.Priority = ThreadPriority.High;
        s_lock = new SpinLock("event loop");
        s_signals = new List<InterruptSignal>();
        s_posted = new List<(SendOrPostCallback, object)>();
        s_work = new ManualResetEvent(false);
        s_context = new Context();
        SynchronizationContext.SetSynchronizationContext(s_context);
    }

    /// <summary>On the loop's thread: runs the loop until the task completes; then returns its result, or throws why it failed.</summary>
    public static T Run<T>(Task<T> task)
    {
        RunUntilCompleted(task);
        return task.GetAwaiter().GetResult();
    }

    /// <summary>On the loop's thread: runs the loop until the task completes; throws why it failed, if it did.</summary>
    public static void Run(Task task)
    {
        RunUntilCompleted(task);
        task.GetAwaiter().GetResult();
    }

    /// <summary>Has the callback run on the loop, soon. From any thread; not from an interrupt handler: raise an InterruptSignal there.</summary>
    public static void Post(Action callback) => s_context.Post(state => ((Action)state)(), callback);

    internal static void Add(InterruptSignal signal)
    {
        using (s_lock.Lock())
            s_signals.Add(signal);
    }

    /// <summary>Has the loop look for work: something was posted, or a signal raised. Safe in an interrupt handler.</summary>
    internal static void Wake() => s_work?.Set();

    private static void RunUntilCompleted(Task task)
    {
        if (!IsLoopThread)
            throw new InvalidOperationException("only the event loop's thread runs it: wait for the task with TaskWaiting.Wait");
        while (!task.IsCompleted)
        {
            // Reset before looking, so what's raised or posted meanwhile sets it again.
            s_work.Reset();
            bool ran = RunSignals();
            ran |= RunPosted();
            if (ran)
                continue;
            Waits++;
            s_work.Wait();
        }
    }

    private static bool RunSignals()
    {
        bool ran = false;
        // By index, and without the lock while a callback runs: a callback may add signals.
        for (int i = 0; ; i++)
        {
            InterruptSignal signal;
            using (s_lock.Lock())
            {
                if (i >= s_signals.Count)
                    return ran;
                signal = s_signals[i];
            }
            ran |= signal.RunIfRaised();
        }
    }

    /// <summary>Runs what had been posted when it started; what that posts waits for the next turn, after the signals.</summary>
    private static bool RunPosted()
    {
        List<(SendOrPostCallback, object)> batch;
        using (s_lock.Lock())
        {
            if (s_posted.Count == 0)
                return false;
            batch = s_posted;
            s_posted = new List<(SendOrPostCallback, object)>();
        }
        foreach (var (callback, state) in batch)
            callback(state);
        return true;
    }

    private sealed class Context : SynchronizationContext
    {
        public override void Post(SendOrPostCallback d, object state)
        {
            if (d == null)
                throw new ArgumentNullException(nameof(d));
            using (s_lock.Lock())
                s_posted.Add((d, state));
            Wake();
        }
    }
}

/// <summary>
/// How an interrupt handler tells the event loop it has work: Raise is safe in a handler
/// (it sets a flag, and wakes the loop's thread), and the loop then runs the callback, once
/// however many times it was raised.
/// </summary>
internal sealed class InterruptSignal
{
    private readonly Action _callback;
    private bool _raised;

    public InterruptSignal(Action callback)
    {
        _callback = callback ?? throw new ArgumentNullException(nameof(callback));
        EventLoop.Add(this);
    }

    public bool IsRaised => Volatile.Read(ref _raised);

    /// <summary>Has the loop run the callback. Safe in an interrupt handler.</summary>
    public void Raise()
    {
        Volatile.Write(ref _raised, true);
        EventLoop.Wake();
    }

    internal bool RunIfRaised()
    {
        if (!Volatile.Read(ref _raised))
            return false;
        // Cleared first: raised again while the callback runs, it runs again.
        Volatile.Write(ref _raised, false);
        _callback();
        return true;
    }
}
