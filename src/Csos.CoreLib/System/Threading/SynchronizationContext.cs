namespace System.Threading;

public delegate void SendOrPostCallback(object state);

/// <summary>
/// Somewhere to run code later: the kernel's event loops are each one. Task.Yield posts to the
/// current one. Each thread has its own Current, once the threads' owner gives the hooks to keep
/// it with (<see cref="SetThreadHooks"/>); until then, there's only one.
/// </summary>
public unsafe class SynchronizationContext
{
    private static SynchronizationContext s_current;
    private static delegate*<SynchronizationContext> s_getCurrent;
    private static delegate*<SynchronizationContext, void> s_setCurrent;

    /// <summary>The running thread's.</summary>
    public static SynchronizationContext Current => s_getCurrent != null ? s_getCurrent() : s_current;

    /// <summary>Makes it the running thread's.</summary>
    public static void SetSynchronizationContext(SynchronizationContext syncContext)
    {
        if (s_setCurrent != null)
            s_setCurrent(syncContext);
        else
            s_current = syncContext;
    }

    /// <summary>
    /// Gives the hooks that keep each thread's Current: get returns the running thread's, and set
    /// makes one the running thread's. What was the only Current becomes the running thread's.
    /// </summary>
    public static void SetThreadHooks(delegate*<SynchronizationContext> get, delegate*<SynchronizationContext, void> set)
    {
        if (get == null || set == null)
            throw new ArgumentNullException(get == null ? nameof(get) : nameof(set));
        s_getCurrent = get;
        s_setCurrent = set;
        set(s_current);
        s_current = null;
    }

    /// <summary>Runs the callback later. This one has nowhere to put it, so runs it now.</summary>
    public virtual void Post(SendOrPostCallback d, object state) => d(state);

    /// <summary>Runs the callback now.</summary>
    public virtual void Send(SendOrPostCallback d, object state) => d(state);
}
