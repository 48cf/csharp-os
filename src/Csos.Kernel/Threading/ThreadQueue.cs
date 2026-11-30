namespace Csos.Kernel.Threading;

/// <summary>
/// Threads in line, first in first out: those ready to run at a priority, or those waiting for
/// something. A thread is in one queue at most, linked through its own field, so queueing
/// allocates nothing (an interrupt handler may wake a thread). Interrupts must be disabled
/// while it's used.
/// </summary>
internal sealed class ThreadQueue
{
    private KernelThread _head, _tail;

    public bool IsEmpty => _head == null;

    public void Enqueue(KernelThread thread)
    {
        thread.Next = null;
        if (_tail == null)
            _head = thread;
        else
            _tail.Next = thread;
        _tail = thread;
        thread.Queue = this;
    }

    /// <summary>The first thread, taken out of the queue; null if it's empty.</summary>
    public KernelThread Dequeue()
    {
        var thread = _head;
        if (thread == null)
            return null;
        _head = thread.Next;
        if (_head == null)
            _tail = null;
        thread.Next = null;
        thread.Queue = null;
        return thread;
    }

    /// <summary>Takes the thread out of the queue, wherever it is in it.</summary>
    public void Remove(KernelThread thread)
    {
        KernelThread previous = null;
        for (var t = _head; t != null; previous = t, t = t.Next)
        {
            if (t != thread)
                continue;
            if (previous == null)
                _head = t.Next;
            else
                previous.Next = t.Next;
            if (_tail == t)
                _tail = previous;
            t.Next = null;
            t.Queue = null;
            return;
        }
    }
}
