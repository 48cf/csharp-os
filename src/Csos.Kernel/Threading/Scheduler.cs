using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Csos.Hardware;
using Csos.Kernel.Boot;
using Csos.Kernel.Interrupts;
using Csos.Kernel.Memory;
using Csos.Kernel.Processors;
using Csos.Kernel.Startup;
using Csos.Kernel.Tasks;
using Csos.Runtime;

namespace Csos.Kernel.Threading;

/// <summary>
/// Decides which kernel thread runs, and switches between them: the ready thread of the highest
/// priority, those of one priority taking turns, each for up to <see cref="SliceMilliseconds"/>;
/// or, with none ready, the idle thread, which halts until an interrupt.
/// </summary>
/// <remarks>
/// <para>
/// A thread stops running when it blocks, yields or finishes, and when it's preempted: at the end
/// of an interrupt (the timer's, when its slice is up; or a device's, whose handler woke a thread
/// of a higher priority), whose handler then switches to another thread, leaving the interrupt's
/// frame on the preempted thread's stack until it's resumed. Waking a thread from another one
/// switches to it at once, if it's more urgent; or, if a processor's idle, interrupts it to run it.
/// </para>
/// <para>
/// The clock is tickless: each processor's timer is set for when its running thread's slice is
/// up (an idle one's for nothing), and the boot processor's, the timekeeper's, also for when the
/// soonest sleeping thread wakes, or the soonest of the clock's delays is due.
/// </para>
/// <para>
/// What the scheduler keeps, and the threads' states and queues, are guarded by its spin lock,
/// taken with interrupts disabled (handlers wake threads). Threads are switched with it held:
/// the thread switched to releases it, and enables interrupts again as they were for it. Code
/// that disables interrupts or preemption is never preempted meanwhile, and mustn't block.
/// </para>
/// </remarks>
internal static unsafe class Scheduler
{
    /// <summary>How long a thread runs for before others at its priority get a turn.</summary>
    public const int SliceMilliseconds = 20;

    private const ulong IdleStackSize = 16 * 1024;

    // Each processor's: the thread it's running, the one it runs when none is ready, a thread that
    // finished on it (whose stack the next thread it runs frees), whether something more urgent
    // than its thread is ready (or its slice is up), whether another processor has interrupted
    // it to run a thread (while it's idle), when its thread's slice is up (in the clock's counts;
    // ulong.MaxValue: never, it's idle), and what its timer's set for (ulong.MaxValue: nothing).
    // The last three are guarded by the lock.
    [ProcessorStatic] private static KernelThread s_current;
    [ProcessorStatic] private static KernelThread s_idle;
    [ProcessorStatic] private static KernelThread s_finished;
    [ProcessorStatic] private static bool s_rescheduleRequested;
    [ProcessorStatic] private static bool s_nudged;
    [ProcessorStatic] private static ulong s_sliceEnd;
    [ProcessorStatic] private static ulong s_timerDeadline;

    // What guards the scheduler's state, and the threads' (their states and queues): taken with
    // interrupts disabled, since handlers wake threads. A thread switching away holds it, and
    // the thread switched to releases it (from its own guard, or ThreadStart, if it's new).
    private static readonly SpinLock s_lock = new("scheduler");

    // The ready threads, by priority.
    private static ThreadQueue[] s_ready;
    // The threads blocked until a tick (a sleep, or a wait's timeout), soonest first.
    private static KernelThread s_sleepers;
    // Every thread with a stack the collector must scan.
    private static List<KernelThread> s_threads;

    [DllImport("*", EntryPoint = "csos_switch_stack")]
    private static extern void SwitchStack(void** saved, void* next);

    [DllImport("*", EntryPoint = "csos_thread_start_address")]
    private static extern ulong ThreadStartAddress();

    /// <summary>The thread this processor is running (null until the scheduler is initialized).</summary>
    public static KernelThread Current => s_current;

    /// <summary>How many times a thread has been switched to.</summary>
    public static ulong Switches { get; private set; }

    /// <summary>
    /// Makes what's running (Main, on the boot stack) the boot thread, and creates the idle
    /// thread; from now on, the collector scans every thread's stack, and a thread using a type
    /// whose static constructor another is running waits for it. The heap must be up; the clock,
    /// once it starts, sets each processor's timer by the scheduler (<see cref="StartTimer"/>).
    /// </summary>
    [StartupTask, Requires<HeapReady>, Requires<BootProcessorReady>, Provides<SchedulerReady>]
    public static void Initialize()
    {
        var image = KernelImage.Current;
        s_ready = new ThreadQueue[3];
        for (int i = 0; i < s_ready.Length; i++)
            s_ready[i] = new ThreadQueue();
        s_threads = new List<KernelThread>();

        var boot = new KernelThread("boot", image->StackTop);
        s_idle = new KernelThread(Idle, "idle", IdleStackSize) { Priority = ThreadPriority.Low };
        s_idle.StackTop = KernelStacks.Allocate(IdleStackSize);
        s_idle.SavedStackPointer = NewStack(s_idle.StackTop);
        s_idle.State = ThreadState.Ready;
        s_threads.Add(boot);
        s_threads.Add(s_idle);
        s_sliceEnd = ulong.MaxValue;
        s_timerDeadline = ulong.MaxValue;
        s_current = boot;
        GC.SetStackScanner(&ScanStacks);
        StaticConstructors.SetThreadHooks(&ThreadToken, &WaitForStaticConstructor);
        System.Threading.SynchronizationContext.SetThreadHooks(&GetSynchronizationContext, &SetSynchronizationContext);
    }

    /// <summary>
    /// For a processor about to be started (the boot processor's is Initialize's): the thread its
    /// stack, which ends at the top, will be, once it runs: its idle thread, which it runs when
    /// nothing's ready there. Created by the processor starting it, which can allocate.
    /// </summary>
    internal static KernelThread CreateIdleThread(string name, ulong stackTop)
    {
        var idle = new KernelThread(name, stackTop) { Priority = ThreadPriority.Low };
        using (Lock())
            s_threads.Add(idle);
        return idle;
    }

    /// <summary>On a processor just started, on its idle thread's stack: makes what's running that thread. Allocates nothing.</summary>
    internal static void StartProcessor(KernelThread idle)
    {
        s_sliceEnd = ulong.MaxValue;
        s_timerDeadline = ulong.MaxValue;
        s_idle = idle;
        s_current = idle;
    }

    private static System.Threading.SynchronizationContext GetSynchronizationContext() => s_current.SynchronizationContext;

    private static void SetSynchronizationContext(System.Threading.SynchronizationContext context) => s_current.SynchronizationContext = context;

    /// <summary>The running thread's token for StaticConstructors: its ID, made even and past what the runtime's states use.</summary>
    private static nint ThreadToken() => (nint)s_current.Id * 2 + 2;

    /// <summary>Waits for another thread to finish running a static constructor: for a millisecond, so it can.</summary>
    private static void WaitForStaticConstructor()
    {
        // Disabled interrupts would keep the other thread from ever running (on one processor).
        if (!Cpu.InterruptsEnabled)
            Panic.Halt($"{s_current} waited, with interrupts disabled, for another thread to run a static constructor");
        KernelThread.Sleep(1);
    }

    /// <summary>KernelThread.Start's: has the thread, whose stack is allocated, run.</summary>
    internal static void Start(KernelThread thread)
    {
        thread.SavedStackPointer = NewStack(thread.StackTop);
        using (Lock())
        {
            s_threads.Add(thread);
            MakeReady(thread);
        }
        PreemptIfRequested();
    }

    /// <summary>
    /// Lays out a new stack as csos_switch_stack leaves one: the registers it restores (zeros),
    /// and a return address of csos_thread_start, which calls ThreadStart; returns the stack
    /// pointer to switch to.
    /// </summary>
    private static void* NewStack(ulong top)
    {
        // How many words csos_switch_stack pops, and which of them it returns to. On x86-64, the
        // return address is popped too, leaving the stack 16-byte aligned for csos_thread_start's call.
        int words = Arch.IsX86_64 ? 7 : Arch.IsAArch64 ? 20 : 26;
        int returnAddress = Arch.IsX86_64 ? 6 : Arch.IsAArch64 ? 11 : 0;
        ulong* stack = (ulong*)top - words;
        for (int i = 0; i < words; i++)
            stack[i] = 0;
        stack[returnAddress] = ThreadStartAddress();
        return stack;
    }

    /// <summary>
    /// Where a new thread starts, on its own stack, holding the scheduler's lock (with interrupts
    /// disabled) that the thread switching to it took: releases it, runs its method, then finishes it.
    /// </summary>
    [UnmanagedCallersOnly(EntryPoint = "csos_thread_entry")]
    private static void ThreadStart()
    {
        FreeFinished();
        var thread = s_current;
        s_lock.Release();
        Cpu.EnableInterrupts();
        try
        {
            thread.Run();
        }
        catch (Exception exception)
        {
            Log.WriteLine($"csos: panic: an exception escaped {thread}: {exception}");
            Panic.Stop();
        }
        Finish();
    }

    /// <summary>The idle thread: halts until an interrupt, whose end switches to whatever it made ready.</summary>
    private static void Idle()
    {
        while (true)
            Cpu.Halt();
    }

    /// <summary>The running thread is done: wakes what's joining it, and switches away for good (the thread switched to releases the lock).</summary>
    private static void Finish()
    {
        s_lock.EnterDisablingInterrupts();
        var thread = s_current;
        thread.State = ThreadState.Finished;
        while (thread.Joiners.Dequeue() is { } joiner)
            Wake(joiner);
        s_finished = thread;
        SwitchAway();
        Panic.Halt("a finished thread was switched back to");
    }

    // ---- Blocking and waking ----

    /// <summary>
    /// Takes the scheduler's lock, with interrupts disabled, until the guard is disposed: for
    /// what changes threads' states and queues (waking one, a wait object's state).
    /// </summary>
    public static SpinLock.Scope Lock() => s_lock.LockDisablingInterrupts();

    /// <summary>
    /// Takes the scheduler's lock for a thread about to block (until disposed, once it's woken),
    /// after checking it may: not in an interrupt handler, nor anywhere else interrupts or
    /// preemption were disabled (whatever disabled them counts on not being preempted).
    /// </summary>
    public static SpinLock.Scope EnterWait()
    {
        if (s_current == null)
            throw new InvalidOperationException("there are no threads to block yet");
        if (!Cpu.InterruptsEnabled)
            Panic.Halt($"{s_current} blocked with interrupts disabled (in an interrupt handler?)");
        if (s_current.PreemptionDisabled > 0)
            Panic.Halt($"{s_current} blocked with preemption disabled (holding a spin lock?)");
        return Lock();
    }

    /// <summary>
    /// Blocks the running thread, in the queue (if any), until it's woken, or the milliseconds
    /// have passed (-1: forever): returns whether it was woken. The scheduler's lock must be held,
    /// from <see cref="EnterWait"/>.
    /// </summary>
    public static bool Block(ThreadQueue queue, int millisecondsTimeout)
    {
        var thread = s_current;
        if (thread == s_idle)
            Panic.Halt("the idle thread blocked");
        thread.State = ThreadState.Blocked;
        thread.TimedOut = false;
        queue?.Enqueue(thread);
        if (millisecondsTimeout >= 0)
            AddSleeper(thread, Clock.Now + Clock.FromMilliseconds((ulong)millisecondsTimeout));
        SwitchAway();
        return !thread.TimedOut;
    }

    /// <summary>
    /// Makes a blocked thread ready again (taking it out of whatever queue it's waiting in). With
    /// the scheduler's lock held (<see cref="Lock"/>); it allocates nothing, so an interrupt
    /// handler may call it. A thread calling it should call <see cref="PreemptIfRequested"/> once
    /// it's released the lock.
    /// </summary>
    public static void Wake(KernelThread thread)
    {
        if (thread.State != ThreadState.Blocked)
            return;
        thread.Queue?.Remove(thread);
        RemoveSleeper(thread);
        MakeReady(thread);
    }

    /// <summary>Lets other threads ready at the same priority (or a higher one) run first.</summary>
    public static void Yield()
    {
        if (s_current == null)
            return;
        if (s_current.PreemptionDisabled > 0)
            Panic.Halt($"{s_current} yielded with preemption disabled (holding a spin lock?)");
        using var _ = Lock();
        Requeue();
        SwitchAway();
    }

    /// <summary>
    /// Switches to a more urgent thread, if one was made ready (or the running one's slice is
    /// up): a thread calls this after waking another, once interrupts are enabled (it does
    /// nothing while they're disabled, or preemption is: whatever disabled them counts on not
    /// being preempted; Preemption's guard calls this again as it ends).
    /// </summary>
    public static void PreemptIfRequested()
    {
        if (!s_rescheduleRequested || !Cpu.InterruptsEnabled || !Preemption.IsEnabled)
            return;
        using var _ = Lock();
        Preempt();
    }

    /// <summary>
    /// At the end of an interrupt (from the interrupt's dispatch, with interrupts disabled, after
    /// its end of interrupt): switches threads if one more urgent was made ready, or the running
    /// one's slice is up. Not after an exception: only an interrupt can come where preempting is
    /// fine (with interrupts enabled).
    /// </summary>
    public static void OnInterruptEnd()
    {
        // With preemption disabled, the request stands: Preemption's guard ending switches then.
        if (s_rescheduleRequested && s_current != null && s_current.PreemptionDisabled == 0)
        {
            using var _ = Lock();
            Preempt();
        }
    }

    /// <summary>Switches threads, if that's still wanted, with the lock held.</summary>
    private static void Preempt()
    {
        if (!s_rescheduleRequested)
            return;
        Requeue();
        SwitchAway();
    }

    // ---- The clock ----

    /// <summary>Whether this processor is the timekeeper: the boot processor, whose timer is set for when sleeping threads wake and the clock's delays are due.</summary>
    internal static bool IsTimekeeper => Processor.Current is not { Id: > 0 };

    /// <summary>The clock started, on the boot processor: sets its timer, for the running thread's slice.</summary>
    internal static void StartTimer()
    {
        using var _ = Lock();
        s_sliceEnd = s_current == null || s_current == s_idle ? ulong.MaxValue : Clock.Now + Clock.FromMilliseconds(SliceMilliseconds);
        s_timerDeadline = 0; // whatever it was set for, set it now
        SetTimer();
    }

    /// <summary>
    /// The timer fired, in its interrupt (it's set for nothing now): wakes the threads whose time
    /// has come (on the timekeeper), ends the running thread's slice if it's up and another of its
    /// priority (or a higher one) is ready, and sets the timer for what's next.
    /// </summary>
    internal static void OnTimer(ulong now)
    {
        if (s_current == null)
            return;
        using var _ = Lock();
        s_timerDeadline = ulong.MaxValue;
        if (IsTimekeeper)
        {
            while (s_sleepers != null && s_sleepers.WakeTime <= now)
            {
                var thread = s_sleepers;
                RemoveSleeper(thread);
                thread.TimedOut = true;
                thread.Queue?.Remove(thread);
                MakeReady(thread);
            }
        }
        if (s_sliceEnd <= now)
        {
            // Up: another turn, unless something's waiting for one. The switch starts a new slice.
            if (AnyReady(s_current.Priority))
            {
                s_sliceEnd = ulong.MaxValue;
                s_rescheduleRequested = true;
            }
            else
            {
                s_sliceEnd = now + Clock.FromMilliseconds(SliceMilliseconds);
            }
        }
        SetTimer();
    }

    /// <summary>In an interrupt, another processor asking (the timekeeper's deadline came sooner): sets this processor's timer again.</summary>
    internal static void ResetTimer()
    {
        using var _ = Lock();
        SetTimer();
    }

    /// <summary>
    /// The soonest sleeping thread or delay may be sooner than the timekeeper's timer is set for:
    /// sets it, if this is the timekeeper; otherwise asks it to (with an interrupt), if so.
    /// </summary>
    internal static void TimekeeperDeadlineChanged()
    {
        using var _ = Lock();
        TimekeeperDeadlineChangedLocked();
    }

    private static void TimekeeperDeadlineChangedLocked()
    {
        if (IsTimekeeper)
        {
            SetTimer();
            return;
        }
        var timekeeper = Processor.All[0];
        if (TimekeeperDeadline() < ProcessorStatics.On(timekeeper.Block, ref s_timerDeadline))
            InterProcessorInterrupts.Send(timekeeper, ProcessorRequest.Timer);
    }

    /// <summary>When the soonest sleeping thread wakes, or the soonest delay is due (ulong.MaxValue: nothing is waiting). With the lock held.</summary>
    private static ulong TimekeeperDeadline() =>
        Math.Min(s_sleepers?.WakeTime ?? ulong.MaxValue, Clock.NextDelay);

    /// <summary>Sets this processor's timer for what's next on it, if that's changed. With the lock held, interrupts disabled.</summary>
    private static void SetTimer()
    {
        if (!Clock.Started)
            return;
        ulong deadline = s_sliceEnd;
        if (IsTimekeeper)
            deadline = Math.Min(deadline, TimekeeperDeadline());
        if (deadline == s_timerDeadline)
            return;
        s_timerDeadline = deadline;
        Clock.SetTimer(deadline);
    }

    /// <summary>Whether a thread of the priority, or a higher one, is ready. Allocates nothing.</summary>
    private static bool AnyReady(ThreadPriority priority)
    {
        for (int i = (int)priority; i < s_ready.Length; i++)
        {
            if (!s_ready[i].IsEmpty)
                return true;
        }
        return false;
    }

    private static void AddSleeper(KernelThread thread, ulong wakeTime)
    {
        thread.WakeTime = wakeTime;
        thread.Sleeping = true;
        KernelThread previous = null;
        var next = s_sleepers;
        while (next != null && next.WakeTime <= wakeTime)
        {
            previous = next;
            next = next.NextSleeper;
        }
        thread.NextSleeper = next;
        if (previous == null)
        {
            s_sleepers = thread;
            TimekeeperDeadlineChangedLocked();
        }
        else
        {
            previous.NextSleeper = thread;
        }
    }

    private static void RemoveSleeper(KernelThread thread)
    {
        if (!thread.Sleeping)
            return;
        thread.Sleeping = false;
        if (s_sleepers == thread)
        {
            s_sleepers = thread.NextSleeper;
        }
        else
        {
            var previous = s_sleepers;
            while (previous.NextSleeper != thread)
                previous = previous.NextSleeper;
            previous.NextSleeper = thread.NextSleeper;
        }
        thread.NextSleeper = null;
    }

    // ---- Switching ----

    /// <summary>
    /// Queues a thread ready to run, asking for a switch if it's more urgent than the running one
    /// (and no switch is asked for already, which would take another thread); otherwise, if
    /// another processor is idle, interrupting it to run it.
    /// </summary>
    private static void MakeReady(KernelThread thread)
    {
        thread.State = ThreadState.Ready;
        s_ready[(int)thread.Priority].Enqueue(thread);
        if (!s_rescheduleRequested && (s_current == s_idle || thread.Priority > s_current.Priority))
            s_rescheduleRequested = true;
        else
            WakeIdleProcessor();
    }

    /// <summary>
    /// Interrupts a processor that's idle (running its idle thread), if there's one that hasn't
    /// been already, to look for something to run. Allocates nothing.
    /// </summary>
    private static void WakeIdleProcessor()
    {
        var current = Processor.Current;
        var all = Processor.All;
        for (int i = 0; i < all.Count; i++)
        {
            var processor = all[i];
            if (processor == current || !processor.IsScheduling)
                continue;
            var running = ProcessorStatics.On(processor.Block, ref s_current);
            ref bool nudged = ref ProcessorStatics.On(processor.Block, ref s_nudged);
            if (running != null && running == ProcessorStatics.On(processor.Block, ref s_idle) && !nudged)
            {
                nudged = true;
                InterProcessorInterrupts.Send(processor, ProcessorRequest.Reschedule);
                return;
            }
        }
    }

    /// <summary>In an interrupt, another processor asking: has this one look for a more urgent thread (it's idle, and one's ready) as the interrupt ends.</summary>
    internal static void RequestReschedule() => s_rescheduleRequested = true;

    /// <summary>Puts the running thread back in line, at the end of its priority's queue (unless it's the idle thread, which is never in one).</summary>
    private static void Requeue()
    {
        var thread = s_current;
        thread.State = ThreadState.Ready;
        if (thread != s_idle)
            s_ready[(int)thread.Priority].Enqueue(thread);
    }

    /// <summary>
    /// Switches to the most urgent ready thread, or the idle thread if none is: the running one has
    /// blocked, finished, or been put back in line. Returns once it's switched back to. With the
    /// scheduler's lock held, which the thread switched to releases (and this one, when it's
    /// switched back to, holds again: the thread switching to it took it).
    /// </summary>
    private static void SwitchAway()
    {
        KernelThread next = null;
        for (int priority = s_ready.Length - 1; priority >= 0 && next == null; priority--)
            next = s_ready[priority].Dequeue();
        next ??= s_idle;
        s_rescheduleRequested = false;
        s_nudged = false;
        s_sliceEnd = next == s_idle || !Clock.Started ? ulong.MaxValue : Clock.Now + Clock.FromMilliseconds(SliceMilliseconds);
        SetTimer();

        var previous = s_current;
        // Put back in line for another (taken off its processor by a more urgent one): an idle processor can run it.
        if (previous.State == ThreadState.Ready && previous != s_idle && next != previous)
            WakeIdleProcessor();
        next.State = ThreadState.Running;
        if (next == previous)
            return;
        s_current = next;
        Switches++;
        fixed (void** saved = &previous.SavedStackPointer)
            SwitchStack(saved, next.SavedStackPointer);
        FreeFinished();
    }

    /// <summary>Frees the stack of the thread that finished, now that something else runs. Allocates nothing.</summary>
    private static void FreeFinished()
    {
        var thread = s_finished;
        if (thread == null)
            return;
        s_finished = null;
        s_threads.Remove(thread);
        KernelStacks.Free(thread.StackTop, thread.StackSize);
        thread.SavedStackPointer = null;
    }

    /// <summary>
    /// The collector's stack scanner: every processor's processor statics; each processor's
    /// running thread's stack, from where it is (this one's from sp, each other's from where it
    /// stopped for the collection); and every other thread's, from where it was switched away from.
    /// </summary>
    private static void ScanStacks(byte* sp)
    {
        Processor.ScanProcessorStatics();
        var current = Processor.Current;
        // By index: enumerating the list would allocate, which a collection can't.
        var all = Processor.All;
        for (int i = 0; i < all.Count; i++)
        {
            var processor = all[i];
            var running = ProcessorStatics.On(processor.Block, ref s_current);
            byte* from = processor == current ? sp : CollectionPause.StoppedAt(processor);
            // Not stopped: it can't be interrupted, so only ever runs its idle thread, which refers to nothing.
            if (running != null && from != null)
                GC.ScanStack(from, (void*)running.StackTop);
        }
        foreach (var thread in s_threads)
        {
            if (thread.State is ThreadState.Ready or ThreadState.Blocked)
                GC.ScanStack(thread.SavedStackPointer, (void*)thread.StackTop);
        }
    }
}
