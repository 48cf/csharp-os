using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Csos.Kernel.Tasks;

/// <summary>
/// A queue on the event loop: what's added waits, in order, for whoever takes it, and whoever
/// takes waits (asynchronously) for what's added, first come first served. It holds at most its
/// capacity: what's added to a full queue is dropped. Only the event loop may touch it (an
/// interrupt handler raises an <see cref="InterruptSignal"/>, whose callback adds).
/// </summary>
internal sealed class AsyncQueue<T>
{
    // The items no one has taken yet: a ring buffer of Count items from _head.
    private readonly T[] _items;
    private int _head;
    // Those waiting to take, first come first served: only while there are no items.
    private readonly List<TaskCompletionSource<T>> _takers = new();

    public AsyncQueue(int capacity)
    {
        if (capacity <= 0)
            throw new ArgumentOutOfRangeException(nameof(capacity));
        _items = new T[capacity];
    }

    /// <summary>How many items are waiting to be taken.</summary>
    public int Count { get; private set; }

    /// <summary>Hands the item to the first taker waiting, or else queues it: false if the queue was full, and the item is dropped.</summary>
    public bool TryAdd(T item)
    {
        while (_takers.Count > 0)
        {
            var taker = _takers[0];
            _takers.RemoveAt(0);
            if (taker.TrySetResult(item))
                return true;
        }
        if (Count == _items.Length)
            return false;
        _items[(_head + Count) % _items.Length] = item;
        Count++;
        return true;
    }

    /// <summary>The first item, if there's one.</summary>
    public bool TryTake(out T item)
    {
        if (Count == 0)
        {
            item = default;
            return false;
        }
        item = _items[_head];
        _items[_head] = default;
        _head = (_head + 1) % _items.Length;
        Count--;
        return true;
    }

    /// <summary>The first item: now if there's one, or when one is added; canceled when the token is.</summary>
    public Task<T> TakeAsync(CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested)
            return Task.FromCanceled<T>(cancellationToken);
        if (TryTake(out T item))
            return Task.FromResult(item);
        var taker = new TaskCompletionSource<T>();
        _takers.Add(taker);
        if (cancellationToken.CanBeCanceled)
        {
            var registration = cancellationToken.Register(() =>
            {
                _takers.Remove(taker);
                taker.TrySetCanceled(cancellationToken);
            });
            taker.Task.GetAwaiter().UnsafeOnCompleted(registration.Dispose);
        }
        return taker.Task;
    }
}
