using System;
using Csos.Kernel.Interrupts;

namespace Csos.Kernel.Threading;

/// <summary>
/// A count of something available: a thread waiting takes one, blocking until there's one, and
/// releasing adds them back. Release allocates nothing, so an interrupt handler may call it.
/// </summary>
internal sealed class Semaphore
{
    private readonly ThreadQueue _waiters = new();
    private int _count;

    public Semaphore(int initialCount)
    {
        if (initialCount < 0)
            throw new ArgumentOutOfRangeException(nameof(initialCount));
        _count = initialCount;
    }

    /// <summary>How many there are to take.</summary>
    public int CurrentCount => _count;

    /// <summary>Takes one, blocking until there's one.</summary>
    public void Wait() => Wait(-1);

    /// <summary>Takes one, blocking until there's one or the milliseconds have passed (-1: forever); returns whether it took one.</summary>
    public bool Wait(int millisecondsTimeout)
    {
        using var _ = Scheduler.EnterWait();
        if (_count > 0)
        {
            _count--;
            return true;
        }
        // Release hands one over before waking the thread.
        return millisecondsTimeout != 0 && Scheduler.Block(_waiters, millisecondsTimeout);
    }

    /// <summary>Adds the count back: to the threads waiting first, which it wakes.</summary>
    public void Release(int count = 1)
    {
        if (count < 1)
            throw new ArgumentOutOfRangeException(nameof(count));
        using (InterruptState.Disable())
        {
            for (; count > 0 && _waiters.Dequeue() is { } waiter; count--)
                Scheduler.Wake(waiter);
            _count += count;
        }
        Scheduler.PreemptIfRequested();
    }
}
