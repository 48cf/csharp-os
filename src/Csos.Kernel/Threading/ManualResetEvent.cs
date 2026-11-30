using Csos.Kernel.Interrupts;

namespace Csos.Kernel.Threading;

/// <summary>
/// A flag threads wait for: while it's set, waiting returns at once; setting it wakes every thread
/// waiting, and it stays set until it's reset. Set allocates nothing, so an interrupt handler may
/// call it.
/// </summary>
internal sealed class ManualResetEvent(bool initialState)
{
    private readonly ThreadQueue _waiters = new();
    private bool _set = initialState;

    public bool IsSet => _set;

    /// <summary>Sets the flag, waking the threads waiting for it.</summary>
    public void Set()
    {
        using (InterruptState.Disable())
        {
            _set = true;
            while (_waiters.Dequeue() is { } waiter)
                Scheduler.Wake(waiter);
        }
        Scheduler.PreemptIfRequested();
    }

    public void Reset()
    {
        using var _ = InterruptState.Disable();
        _set = false;
    }

    /// <summary>Blocks until the flag is set.</summary>
    public void Wait() => Wait(-1);

    /// <summary>Blocks until the flag is set or the milliseconds have passed (-1: forever); returns whether it was set.</summary>
    public bool Wait(int millisecondsTimeout)
    {
        using var _ = Scheduler.EnterWait();
        return _set || (millisecondsTimeout != 0 && Scheduler.Block(_waiters, millisecondsTimeout));
    }
}
