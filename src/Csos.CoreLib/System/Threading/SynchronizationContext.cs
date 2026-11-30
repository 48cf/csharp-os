namespace System.Threading;

public delegate void SendOrPostCallback(object state);

/// <summary>
/// Somewhere to run code later: the kernel's event loop is one. Task.Yield posts to the
/// current one. There's only one Current, since csos has no threads.
/// </summary>
public class SynchronizationContext
{
    private static SynchronizationContext s_current;

    public static SynchronizationContext Current => s_current;

    public static void SetSynchronizationContext(SynchronizationContext syncContext) => s_current = syncContext;

    /// <summary>Runs the callback later. This one has nowhere to put it, so runs it now.</summary>
    public virtual void Post(SendOrPostCallback d, object state) => d(state);

    /// <summary>Runs the callback now.</summary>
    public virtual void Send(SendOrPostCallback d, object state) => d(state);
}
