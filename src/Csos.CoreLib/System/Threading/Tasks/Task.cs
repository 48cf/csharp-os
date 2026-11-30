using System.Collections.Generic;
using System.Runtime.CompilerServices;

namespace System.Threading.Tasks;

/// <summary>Where a task is: running, or done one of three ways.</summary>
public enum TaskStatus
{
    /// <summary>Not done yet (.NET also tells apart created, scheduled and running; csos has nothing to schedule a task on).</summary>
    Running = 3,
    RanToCompletion = 5,
    Canceled = 6,
    Faulted = 7,
}

/// <summary>
/// Work that finishes later: what an async method returns, and what await waits for.
/// </summary>
/// <remarks>
/// csos has no threads, so a task never runs anything itself: an async method's code runs
/// in whatever calls it, up to its first await of something unfinished, and the rest runs when
/// that finishes. Continuations run right away, on the stack of whatever completes the task.
/// Tasks aren't thread-safe: complete them where the code awaiting them runs (the kernel's
/// event loop), never from an interrupt handler. Nothing can block, so Wait doesn't exist,
/// and Result of an unfinished task throws instead of waiting.
/// </remarks>
public class Task
{
    private TaskStatus _status;
    private Exception _exception;
    // What to run when the task is done: null, an Action, or a List<Action> of them.
    private object _continuations;

    private static Task s_completedTask;

    internal Task()
    {
        _status = TaskStatus.Running;
    }

    private Task(TaskStatus status)
    {
        _status = status;
    }

    /// <summary>A task that has already completed.</summary>
    public static Task CompletedTask => s_completedTask ??= new Task(TaskStatus.RanToCompletion);

    public TaskStatus Status => _status;
    public bool IsCompleted => _status != TaskStatus.Running;
    public bool IsCompletedSuccessfully => _status == TaskStatus.RanToCompletion;
    public bool IsFaulted => _status == TaskStatus.Faulted;
    public bool IsCanceled => _status == TaskStatus.Canceled;

    public TaskAwaiter GetAwaiter() => new TaskAwaiter(this);

    public static Task<TResult> FromResult<TResult>(TResult result)
    {
        var task = new Task<TResult>();
        task.TrySetResult(result);
        return task;
    }

    public static Task FromException(Exception exception)
    {
        var task = new Task();
        task.TrySetException(exception);
        return task;
    }

    public static Task<TResult> FromException<TResult>(Exception exception)
    {
        var task = new Task<TResult>();
        task.TrySetException(exception);
        return task;
    }

    /// <summary>A task canceled by the token, which must be canceled.</summary>
    public static Task FromCanceled(CancellationToken cancellationToken)
    {
        if (!cancellationToken.IsCancellationRequested)
            throw new ArgumentOutOfRangeException(nameof(cancellationToken));
        var task = new Task();
        task.TrySetCanceled(cancellationToken);
        return task;
    }

    public static Task<TResult> FromCanceled<TResult>(CancellationToken cancellationToken)
    {
        if (!cancellationToken.IsCancellationRequested)
            throw new ArgumentOutOfRangeException(nameof(cancellationToken));
        var task = new Task<TResult>();
        task.TrySetCanceled(cancellationToken);
        return task;
    }

    /// <summary>
    /// An awaitable that finishes the async method later: posted to
    /// SynchronizationContext.Current, or, with none, right away.
    /// </summary>
    public static YieldAwaitable Yield() => default;

    /// <summary>A task that completes when all the tasks have: faulted with the first fault among them, if any.</summary>
    public static Task WhenAll(params Task[] tasks)
    {
        if (tasks == null)
            throw new ArgumentNullException(nameof(tasks));
        var all = new Task();
        int remaining = tasks.Length;
        if (remaining == 0)
        {
            all.TrySetResult();
            return all;
        }
        foreach (var task in tasks)
        {
            if (task == null)
                throw new ArgumentException("A task was null.", nameof(tasks));
            task.AddContinuation(() =>
            {
                if (--remaining == 0 && !all.TryFailLike(tasks))
                    all.TrySetResult();
            });
        }
        return all;
    }

    /// <summary>A task that completes with the results of all the tasks, in order, when they have all completed.</summary>
    public static Task<TResult[]> WhenAll<TResult>(params Task<TResult>[] tasks)
    {
        var all = new Task<TResult[]>();
        WhenAll((Task[])tasks).AddContinuation(() =>
        {
            if (all.TryFailLike(tasks))
                return;
            var results = new TResult[tasks.Length];
            for (int i = 0; i < tasks.Length; i++)
                results[i] = tasks[i].Result;
            all.TrySetResult(results);
        });
        return all;
    }

    /// <summary>A task that completes when the first of the tasks does, with that task as its result.</summary>
    public static Task<Task> WhenAny(params Task[] tasks)
    {
        if (tasks == null)
            throw new ArgumentNullException(nameof(tasks));
        if (tasks.Length == 0)
            throw new ArgumentException("There must be at least one task.", nameof(tasks));
        var any = new Task<Task>();
        foreach (var task in tasks)
        {
            if (task == null)
                throw new ArgumentException("A task was null.", nameof(tasks));
            task.AddContinuation(() => any.TrySetResult(task));
        }
        return any;
    }

    /// <summary>
    /// Has the action run once the task is done: right now if it already is. That's all await
    /// needs, so tasks don't have .NET's ContinueWith.
    /// </summary>
    internal void AddContinuation(Action continuation)
    {
        if (IsCompleted)
        {
            continuation();
            return;
        }
        switch (_continuations)
        {
            case null:
                _continuations = continuation;
                break;
            case Action first:
                _continuations = new List<Action> { first, continuation };
                break;
            default:
                ((List<Action>)_continuations).Add(continuation);
                break;
        }
    }

    internal bool TrySetResult() => TryComplete(TaskStatus.RanToCompletion, null);

    internal bool TrySetException(Exception exception)
    {
        if (exception == null)
            throw new ArgumentNullException(nameof(exception));
        return TryComplete(TaskStatus.Faulted, exception);
    }

    /// <summary>What an async method's exception does to its task: an OperationCanceledException cancels it, anything else faults it.</summary>
    internal bool TrySetExceptionFromAsyncMethod(Exception exception) =>
        exception is OperationCanceledException canceled ? TrySetCanceled(canceled) : TrySetException(exception);

    internal bool TrySetCanceled(CancellationToken token = default) => TryComplete(TaskStatus.Canceled, new TaskCanceledException(token));

    /// <summary>Finishes the task as canceled because of the exception (an async method threw it), which await throws again.</summary>
    internal bool TrySetCanceled(OperationCanceledException exception) => TryComplete(TaskStatus.Canceled, exception);

    /// <summary>If any of the tasks failed, finishes this one the same way (the first fault, else canceled), and returns true.</summary>
    private bool TryFailLike(Task[] tasks)
    {
        Exception fault = null;
        bool canceled = false;
        foreach (var task in tasks)
        {
            if (task.IsFaulted)
                fault ??= task._exception;
            canceled |= task.IsCanceled;
        }
        if (fault != null)
            TrySetException(fault);
        else if (canceled)
            TrySetCanceled(default(CancellationToken));
        else
            return false;
        return true;
    }

    private bool TryComplete(TaskStatus status, Exception exception)
    {
        if (IsCompleted)
            return false;
        _exception = exception;
        _status = status;
        object continuations = _continuations;
        _continuations = null;
        if (continuations is Action action)
            action();
        else if (continuations is List<Action> list)
        {
            foreach (var continuation in list)
                continuation();
        }
        return true;
    }

    /// <summary>What await does once the task is done: nothing, or throw why it failed.</summary>
    internal void ThrowIfUnsuccessful()
    {
        switch (_status)
        {
            case TaskStatus.RanToCompletion:
                return;
            case TaskStatus.Faulted:
            case TaskStatus.Canceled:
                throw _exception;
            default:
                throw new InvalidOperationException("The task hasn't completed, and csos has no threads to wait on it with.");
        }
    }
}

/// <summary>A task that produces a value.</summary>
public class Task<TResult> : Task
{
    private TResult _result;

    internal Task()
    {
    }

    /// <summary>The value, once the task has completed successfully. Throws why it didn't, or that it hasn't yet (nothing can wait).</summary>
    public TResult Result
    {
        get
        {
            ThrowIfUnsuccessful();
            return _result;
        }
    }

    public new TaskAwaiter<TResult> GetAwaiter() => new TaskAwaiter<TResult>(this);

    internal bool TrySetResult(TResult result)
    {
        if (IsCompleted)
            return false;
        _result = result;
        return TrySetResult();
    }
}

/// <summary>What awaiting a canceled task throws.</summary>
public class TaskCanceledException : OperationCanceledException
{
    public TaskCanceledException() : base("A task was canceled.") { }
    public TaskCanceledException(string message) : base(message) { }
    public TaskCanceledException(string message, Exception innerException) : base(message, innerException) { }
    public TaskCanceledException(CancellationToken token) : base("A task was canceled.", token) { }
}
