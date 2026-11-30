using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace Csos.Kernel.Tasks;

/// <summary>
/// Mutual exclusion for async code on the event loop: one holder at a time, the rest waiting
/// (asynchronously), first come first served. <c>using (await l.LockAsync())</c> holds it to
/// the end of the block, across awaits. Only the event loop may touch it.
/// </summary>
internal sealed class AsyncLock
{
    private readonly List<TaskCompletionSource<Holder>> _waiting = new();
    private bool _held;

    /// <summary>Completes when the lock is the caller's: now if it's free, or when its holders before have released it. Dispose what it gives to release it.</summary>
    public Task<Holder> LockAsync()
    {
        if (!_held)
        {
            _held = true;
            return Task.FromResult(new Holder(this));
        }
        var waiter = new TaskCompletionSource<Holder>();
        _waiting.Add(waiter);
        return waiter.Task;
    }

    private void Release()
    {
        if (_waiting.Count == 0)
        {
            _held = false;
            return;
        }
        // Straight to the next in line: it stays held.
        var next = _waiting[0];
        _waiting.RemoveAt(0);
        next.TrySetResult(new Holder(this));
    }

    /// <summary>The lock, held: disposing it releases it.</summary>
    public readonly struct Holder(AsyncLock owner) : IDisposable
    {
        public void Dispose() => owner?.Release();
    }
}
