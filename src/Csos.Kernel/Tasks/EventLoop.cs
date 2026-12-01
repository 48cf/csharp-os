using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Csos.Kernel.Startup;
using Csos.Kernel.Threading;

namespace Csos.Kernel.Tasks;

/// <summary>
/// Where the kernel's async code runs: a loop, on a thread of its own, that runs what's posted
/// to it and what interrupts have signaled, and blocks when there's nothing to do. There's one,
/// <see cref="Main"/>, on the boot thread (which runs it at a high priority); a thread made a
/// loop's is that loop's for good.
/// </summary>
/// <remarks>
/// <para>
/// Tasks aren't safe to touch from an interrupt handler, which can't allocate either. So a
/// driver's handler only raises an <see cref="InterruptSignal"/>, which wakes its loop, and the
/// loop runs the signal's callback, which completes the tasks waiting on the driver. Awaiting in
/// the kernel's code then works the way it does anywhere: the rest of the async method runs when
/// the task completes, on the loop.
/// </para>
/// <para>
/// Nor are tasks thread-safe: they, and the async code's state, belong to the loop that
/// completes them, and its continuations run there, whichever loop awaited. Other threads hand a
/// loop work with Post, which is safe from any thread, and block on a task with TaskWaiting.Wait.
/// </para>
/// </remarks>
internal sealed class EventLoop
{
    private readonly KernelThread _thread;
    private readonly Context _context;
    private readonly List<InterruptSignal> _signals = new();
    // What's been posted, from any thread, but never an interrupt handler.
    private List<(SendOrPostCallback Callback, object State)> _posted = new();
    // Set when there's something to do: a signal raised, or something posted.
    private readonly ManualResetEvent _work = new(false);
    // What guards the lists of signals and of what's been posted (never taken in an interrupt handler).
    private readonly SpinLock _lock;

    /// <summary>Makes the thread the loop's (and the loop its synchronization context); it then runs the loop with Run.</summary>
    public EventLoop(KernelThread thread, string name)
    {
        if (thread == null)
            throw new ArgumentNullException(nameof(thread));
        if (thread.Loop != null)
            throw new InvalidOperationException($"{thread} is {thread.Loop}'s already");
        Name = name;
        _thread = thread;
        _lock = new SpinLock(name);
        _context = new Context(this);
        thread.SynchronizationContext = _context;
        thread.Loop = this;
    }

    /// <summary>The boot thread's loop, which runs the drivers' work (null until it's initialized).</summary>
    public static EventLoop Main { get; private set; }

    /// <summary>The running thread's loop: null if it isn't a loop's.</summary>
    public static EventLoop Current => KernelThread.Current?.Loop;

    public string Name { get; }

    /// <summary>The thread that runs it.</summary>
    public KernelThread Thread => _thread;

    /// <summary>Times the loop found nothing to do, and blocked.</summary>
    public ulong Waits { get; private set; }

    /// <summary>Whether the running thread is the loop's.</summary>
    public bool IsCurrent => KernelThread.Current == _thread;

    /// <summary>Makes the running thread the main loop's (the scheduler must be up), at a high priority: it runs the drivers' work.</summary>
    [StartupTask, Requires<SchedulerReady>, Provides<EventLoopReady>]
    public static void Initialize()
    {
        var boot = KernelThread.Current;
        boot.Priority = ThreadPriority.High;
        Main = new EventLoop(boot, "main event loop");
    }

    /// <summary>On the loop's thread: runs the loop until the task completes; then returns its result, or throws why it failed.</summary>
    public T Run<T>(Task<T> task)
    {
        RunUntilCompleted(task);
        return task.GetAwaiter().GetResult();
    }

    /// <summary>On the loop's thread: runs the loop until the task completes; throws why it failed, if it did.</summary>
    public void Run(Task task)
    {
        RunUntilCompleted(task);
        task.GetAwaiter().GetResult();
    }

    /// <summary>Has the callback run on the loop, soon. From any thread; not from an interrupt handler: raise an InterruptSignal there.</summary>
    public void Post(Action callback)
    {
        if (callback == null)
            throw new ArgumentNullException(nameof(callback));
        _context.Post(state => ((Action)state)(), callback);
    }

    public override string ToString() => Name;

    internal void Add(InterruptSignal signal)
    {
        using (_lock.Lock())
            _signals.Add(signal);
    }

    /// <summary>Has the loop look for work: something was posted, or a signal raised. Safe in an interrupt handler.</summary>
    internal void Wake() => _work.Set();

    private void RunUntilCompleted(Task task)
    {
        if (task == null)
            throw new ArgumentNullException(nameof(task));
        if (!IsCurrent)
            throw new InvalidOperationException($"only {Name}'s thread runs it: wait for the task with TaskWaiting.Wait");
        while (!task.IsCompleted)
        {
            // Reset before looking, so what's raised or posted meanwhile sets it again.
            _work.Reset();
            bool ran = RunSignals();
            ran |= RunPosted();
            if (ran)
                continue;
            Waits++;
            _work.Wait();
        }
    }

    private bool RunSignals()
    {
        bool ran = false;
        // By index, and without the lock while a callback runs: a callback may add signals.
        for (int i = 0; ; i++)
        {
            InterruptSignal signal;
            using (_lock.Lock())
            {
                if (i >= _signals.Count)
                    return ran;
                signal = _signals[i];
            }
            ran |= signal.RunIfRaised();
        }
    }

    /// <summary>Runs what had been posted when it started; what that posts waits for the next turn, after the signals.</summary>
    private bool RunPosted()
    {
        List<(SendOrPostCallback, object)> batch;
        using (_lock.Lock())
        {
            if (_posted.Count == 0)
                return false;
            batch = _posted;
            _posted = new List<(SendOrPostCallback, object)>();
        }
        foreach (var (callback, state) in batch)
            callback(state);
        return true;
    }

    private sealed class Context(EventLoop loop) : SynchronizationContext
    {
        public override void Post(SendOrPostCallback d, object state)
        {
            if (d == null)
                throw new ArgumentNullException(nameof(d));
            using (loop._lock.Lock())
                loop._posted.Add((d, state));
            loop.Wake();
        }
    }
}

/// <summary>
/// How an interrupt handler tells an event loop it has work: Raise is safe in a handler
/// (it sets a flag, and wakes the loop's thread), and the loop then runs the callback, once
/// however many times it was raised.
/// </summary>
internal sealed class InterruptSignal
{
    private readonly Action _callback;
    private bool _raised;

    /// <summary>A signal whose callback runs on the loop.</summary>
    public InterruptSignal(EventLoop loop, Action callback)
    {
        Loop = loop ?? throw new ArgumentNullException(nameof(loop));
        _callback = callback ?? throw new ArgumentNullException(nameof(callback));
        loop.Add(this);
    }

    /// <summary>The loop that runs the callback.</summary>
    public EventLoop Loop { get; }

    public bool IsRaised => Volatile.Read(ref _raised);

    /// <summary>Has the loop run the callback. Safe in an interrupt handler.</summary>
    public void Raise()
    {
        Volatile.Write(ref _raised, true);
        Loop.Wake();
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
