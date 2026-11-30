using System;
using Csos.Kernel.Interrupts;

namespace Csos.Kernel.Threading;

/// <summary>
/// A lock for threads: one thread holds it at a time, and the others wanting it block until it's
/// their turn, first come first served: <c>using (mutex.Lock()) { ... }</c>. It isn't recursive:
/// a thread taking a lock it holds throws.
/// </summary>
internal sealed class Mutex
{
    private readonly ThreadQueue _waiters = new();
    private KernelThread _owner;

    /// <summary>Whether the running thread holds it.</summary>
    public bool IsHeldByCurrentThread => _owner != null && _owner == KernelThread.Current;

    /// <summary>Blocks until the running thread holds the lock; disposing what it returns releases it.</summary>
    public Scope Lock()
    {
        Enter();
        return new Scope(this);
    }

    /// <summary>Blocks until the running thread holds the lock.</summary>
    public void Enter()
    {
        var current = KernelThread.Current;
        using var _ = Scheduler.EnterWait();
        if (_owner == null)
        {
            _owner = current;
            return;
        }
        if (_owner == current)
            throw new InvalidOperationException("the thread holds the mutex already");
        // Exit hands it over before waking the thread.
        Scheduler.Block(_waiters, -1);
    }

    /// <summary>Takes the lock if it's free; returns whether the running thread holds it now.</summary>
    public bool TryEnter()
    {
        using var _ = InterruptState.Disable();
        if (_owner != null)
            return false;
        _owner = KernelThread.Current;
        return true;
    }

    /// <summary>Releases the lock, which the running thread holds: hands it to the first thread waiting.</summary>
    public void Exit()
    {
        using (InterruptState.Disable())
        {
            if (_owner != KernelThread.Current)
                throw new InvalidOperationException("the thread doesn't hold the mutex");
            _owner = _waiters.Dequeue();
            if (_owner != null)
                Scheduler.Wake(_owner);
        }
        Scheduler.PreemptIfRequested();
    }

    /// <summary>From Mutex.Lock: disposing it releases the lock.</summary>
    public readonly ref struct Scope
    {
        private readonly Mutex _mutex;

        internal Scope(Mutex mutex) => _mutex = mutex;

        public void Dispose() => _mutex?.Exit();
    }
}
