using System;
using System.Threading;
using Csos.Kernel.Interrupts;
using Csos.Kernel.Memory;
using Csos.Kernel.Tasks;

namespace Csos.Kernel.Threading;

/// <summary>How soon a ready thread runs: always before any of a lower priority.</summary>
internal enum ThreadPriority
{
    Low,
    Normal,
    /// <summary>The event loop's: it runs the drivers' work, so it goes first.</summary>
    High,
}

/// <summary>Where a thread is in its life.</summary>
internal enum ThreadState
{
    /// <summary>Created, not started yet.</summary>
    Unstarted,
    /// <summary>Waiting for its turn to run.</summary>
    Ready,
    Running,
    /// <summary>Waiting for something: a lock, an event, the time to pass.</summary>
    Blocked,
    /// <summary>Its method has returned.</summary>
    Finished,
}

/// <summary>
/// A thread of the kernel's: a method running on a stack of its own, preempted by the
/// scheduler when its time is up (or something more urgent is ready), and free to block.
/// </summary>
/// <remarks>
/// The kernel's async code runs on event loops' threads (the boot thread's is the main one), and
/// isn't thread-safe: tasks and what they guard belong to a loop. Another thread gets work done
/// there with EventLoop.Post, and waits for a task with TaskWaiting.Wait.
/// An exception escaping a thread's method stops the kernel.
/// </remarks>
internal sealed unsafe class KernelThread
{
    /// <summary>How big a thread's stack is, unless it's given a size.</summary>
    public const ulong DefaultStackSize = 64 * 1024;

    private static int s_lastId;

    private readonly Action _start;

    // The scheduler's: the stack's top and size (0 for the boot stack, which isn't freed), where
    // its stack pointer was left while it isn't running, which queue it's in, and when it wakes.
    internal ulong StackTop;
    internal ulong StackSize;
    internal void* SavedStackPointer;
    internal KernelThread Next;
    internal ThreadQueue Queue;
    internal KernelThread NextSleeper;
    internal ulong WakeTime;
    internal bool Sleeping;
    internal bool TimedOut;
    // How many Preemption.Disable guards it's in (the thread's, not the processor's: see Preemption).
    internal int PreemptionDisabled;
    internal readonly ThreadQueue Joiners = new();
    // Its SynchronizationContext.Current, and the event loop it runs, if it's one's.
    internal System.Threading.SynchronizationContext SynchronizationContext;
    internal EventLoop Loop;

    /// <summary>A thread that will run the method once started, on a stack of the size (rounded up to pages).</summary>
    public KernelThread(Action start, string name = null, ulong stackSize = DefaultStackSize)
    {
        _start = start ?? throw new ArgumentNullException(nameof(start));
        if (stackSize == 0 || stackSize > KernelStacks.MaxSize)
            throw new ArgumentOutOfRangeException(nameof(stackSize));
        Name = name;
        StackSize = stackSize;
        Id = Interlocked.Increment(ref s_lastId);
    }

    /// <summary>The thread already running on the boot stack, which ends at the top.</summary>
    internal KernelThread(string name, ulong stackTop)
    {
        Name = name;
        StackTop = stackTop;
        Id = Interlocked.Increment(ref s_lastId);
        State = ThreadState.Running;
    }

    /// <summary>The thread that's running.</summary>
    public static KernelThread Current => Scheduler.Current;

    public string Name { get; }

    /// <summary>A number no other thread has had.</summary>
    public int Id { get; }

    public ThreadState State { get; internal set; }

    /// <summary>How soon it runs when ready; changing it takes effect the next time it's queued.</summary>
    public ThreadPriority Priority { get; set; } = ThreadPriority.Normal;

    /// <summary>Whether it's been started and hasn't finished.</summary>
    public bool IsAlive => State is not (ThreadState.Unstarted or ThreadState.Finished);

    /// <summary>Has it run its method: it's ready to, and runs when the scheduler gets to it.</summary>
    public void Start()
    {
        if (State != ThreadState.Unstarted || StackTop != 0)
            throw new InvalidOperationException("the thread has been started already");
        StackTop = KernelStacks.Allocate(StackSize);
        Scheduler.Start(this);
    }

    internal void Run() => _start();

    /// <summary>Blocks until the thread has finished.</summary>
    public void Join() => Join(-1);

    /// <summary>Blocks until the thread has finished, or the milliseconds have passed (-1: forever); returns whether it finished.</summary>
    public bool Join(int millisecondsTimeout)
    {
        if (this == Current)
            throw new InvalidOperationException("a thread can't wait for itself to finish");
        if (State == ThreadState.Unstarted)
            throw new InvalidOperationException("the thread hasn't been started");
        using var _ = Scheduler.EnterWait();
        return State == ThreadState.Finished || Scheduler.Block(Joiners, millisecondsTimeout);
    }

    /// <summary>Blocks the running thread for (at least) the milliseconds; 0 just lets other ready threads run.</summary>
    public static void Sleep(int milliseconds)
    {
        if (milliseconds < 0)
            throw new ArgumentOutOfRangeException(nameof(milliseconds));
        if (milliseconds == 0)
        {
            Yield();
            return;
        }
        using var _ = Scheduler.EnterWait();
        Scheduler.Block(null, milliseconds);
    }

    /// <summary>Lets other threads ready at the same priority (or a higher one) run first.</summary>
    public static void Yield() => Scheduler.Yield();

    public override string ToString() => Name ?? $"thread {Id}";
}
