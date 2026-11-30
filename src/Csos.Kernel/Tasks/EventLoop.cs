using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Csos.Hardware.X64;
using Csos.Kernel.Interrupts;

namespace Csos.Kernel.Tasks;

/// <summary>
/// Where the kernel's async code runs: one loop that runs what's posted to it and what
/// interrupts have signaled, and halts when there's nothing to do.
/// </summary>
/// <remarks>
/// Tasks aren't safe to touch from an interrupt handler, which can't allocate either. So a
/// driver's handler only raises an <see cref="InterruptSignal"/>, and the loop runs the
/// signal's callback, which completes the tasks waiting on the driver. Awaiting in the
/// kernel's code then works the way it does anywhere: the rest of the async method runs
/// when the task completes, on the loop.
/// </remarks>
internal static class EventLoop
{
    private static Context s_context;
    private static List<InterruptSignal> s_signals;
    // What's been posted (only from the loop's own code, never an interrupt handler).
    private static List<(SendOrPostCallback Callback, object State)> s_posted;

    /// <summary>Iterations of the loop that found nothing to do, and halted.</summary>
    public static ulong Halts { get; private set; }

    public static void Initialize()
    {
        s_signals = new List<InterruptSignal>();
        s_posted = new List<(SendOrPostCallback, object)>();
        s_context = new Context();
        SynchronizationContext.SetSynchronizationContext(s_context);
    }

    /// <summary>Runs the loop until the task completes; then returns its result, or throws why it failed.</summary>
    public static T Run<T>(Task<T> task)
    {
        RunUntilCompleted(task);
        return task.GetAwaiter().GetResult();
    }

    /// <summary>Runs the loop until the task completes; throws why it failed, if it did.</summary>
    public static void Run(Task task)
    {
        RunUntilCompleted(task);
        task.GetAwaiter().GetResult();
    }

    /// <summary>Has the callback run on the loop, soon. Not from an interrupt handler: raise an InterruptSignal there.</summary>
    public static void Post(Action callback) => s_context.Post(state => ((Action)state)(), callback);

    internal static void Add(InterruptSignal signal)
    {
        nuint flags = Idt.Disable();
        s_signals.Add(signal);
        Idt.Restore(flags);
    }

    private static void RunUntilCompleted(Task task)
    {
        while (!task.IsCompleted)
        {
            bool ran = RunSignals();
            ran |= RunPosted();
            if (ran)
                continue;
            // Nothing to do: wait for an interrupt, unless one has signaled since the check.
            Cpu.DisableInterrupts();
            if (AnySignalRaised())
                Cpu.EnableInterrupts();
            else
            {
                Halts++;
                Cpu.EnableInterruptsAndHalt();
            }
        }
    }

    private static bool RunSignals()
    {
        bool ran = false;
        // By index: a callback may add signals.
        for (int i = 0; i < s_signals.Count; i++)
            ran |= s_signals[i].RunIfRaised();
        return ran;
    }

    /// <summary>Runs what had been posted when it started; what that posts waits for the next turn, after the signals.</summary>
    private static bool RunPosted()
    {
        if (s_posted.Count == 0)
            return false;
        var batch = s_posted;
        s_posted = new List<(SendOrPostCallback, object)>();
        foreach (var (callback, state) in batch)
            callback(state);
        return true;
    }

    private static bool AnySignalRaised()
    {
        foreach (var signal in s_signals)
        {
            if (signal.IsRaised)
                return true;
        }
        return false;
    }

    private sealed class Context : SynchronizationContext
    {
        public override void Post(SendOrPostCallback d, object state)
        {
            if (d == null)
                throw new ArgumentNullException(nameof(d));
            s_posted.Add((d, state));
        }
    }
}

/// <summary>
/// How an interrupt handler tells the event loop it has work: Raise is safe in a handler
/// (it only sets a flag), and the loop then runs the callback, once however many times it
/// was raised.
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
    public void Raise() => Volatile.Write(ref _raised, true);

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
