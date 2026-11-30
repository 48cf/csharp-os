using System.Threading;
using System.Threading.Tasks;

namespace System.Runtime.CompilerServices;

/// <summary>An awaiter: await calls OnCompleted, to have the rest of the async method run once the awaited work is done.</summary>
public interface INotifyCompletion
{
    void OnCompleted(Action continuation);
}

/// <summary>
/// An awaiter whose UnsafeOnCompleted doesn't carry the ExecutionContext over, which await
/// prefers. csos has no ExecutionContext, so the two are the same.
/// </summary>
public interface ICriticalNotifyCompletion : INotifyCompletion
{
    void UnsafeOnCompleted(Action continuation);
}

/// <summary>What await on a Task uses.</summary>
public readonly struct TaskAwaiter : ICriticalNotifyCompletion
{
    private readonly Task _task;

    internal TaskAwaiter(Task task)
    {
        _task = task;
    }

    public bool IsCompleted => _task.IsCompleted;
    public void OnCompleted(Action continuation) => _task.AddContinuation(continuation);
    public void UnsafeOnCompleted(Action continuation) => _task.AddContinuation(continuation);
    public void GetResult() => _task.ThrowIfUnsuccessful();
}

/// <summary>What await on a Task&lt;TResult&gt; uses.</summary>
public readonly struct TaskAwaiter<TResult> : ICriticalNotifyCompletion
{
    private readonly Task<TResult> _task;

    internal TaskAwaiter(Task<TResult> task)
    {
        _task = task;
    }

    public bool IsCompleted => _task.IsCompleted;
    public void OnCompleted(Action continuation) => _task.AddContinuation(continuation);
    public void UnsafeOnCompleted(Action continuation) => _task.AddContinuation(continuation);
    public TResult GetResult() => _task.Result;
}

/// <summary>What Task.Yield returns.</summary>
public readonly struct YieldAwaitable
{
    public YieldAwaiter GetAwaiter() => default;

    public readonly struct YieldAwaiter : ICriticalNotifyCompletion
    {
        public bool IsCompleted => false;

        public void OnCompleted(Action continuation) => UnsafeOnCompleted(continuation);

        public void UnsafeOnCompleted(Action continuation)
        {
            var context = SynchronizationContext.Current;
            if (context == null)
                continuation();
            else
                context.Post(state => ((Action)state)(), continuation);
        }

        public void GetResult()
        {
        }
    }
}
