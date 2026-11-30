namespace Csos.Kernel.Threading;

/// <summary>
/// Keeping the running thread from being preempted, or moved to another processor, for a while:
/// <c>using (Preemption.Disable()) { ... }</c>. Interrupts still come; at the end, if the scheduler
/// wanted to switch meanwhile, it does. Nested, it lasts until the outermost one ends. A thread
/// mustn't block meanwhile.
/// </summary>
/// <remarks>
/// The count is the thread's, not the processor's: counting is a read and a write, between which
/// the thread could be moved to another processor, whose count it would then write. The thread's
/// own count goes wherever it does.
/// </remarks>
internal static class Preemption
{
    /// <summary>Whether the running thread may be preempted (it may, before there are threads... though nothing would preempt it).</summary>
    public static bool IsEnabled => KernelThread.Current is not { PreemptionDisabled: > 0 };

    /// <summary>Keeps the running thread from being preempted until the guard is disposed.</summary>
    public static PreemptionDisabled Disable()
    {
        var thread = KernelThread.Current;
        if (thread != null)
            thread.PreemptionDisabled++;
        return new PreemptionDisabled(thread);
    }

    internal static void Enable(KernelThread thread)
    {
        if (thread != null && --thread.PreemptionDisabled == 0)
            Scheduler.PreemptIfRequested();
    }
}

/// <summary>From Preemption.Disable: disposing it lets the thread be preempted again (once the outermost one is).</summary>
internal readonly ref struct PreemptionDisabled
{
    private readonly KernelThread _thread;

    internal PreemptionDisabled(KernelThread thread) => _thread = thread;

    public void Dispose() => Preemption.Enable(_thread);
}
