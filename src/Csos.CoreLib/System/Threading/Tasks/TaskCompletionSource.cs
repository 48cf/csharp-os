namespace System.Threading.Tasks;

/// <summary>A task that whoever holds this completes: how code that isn't async (a driver, say) gives out a task.</summary>
public class TaskCompletionSource
{
    public TaskCompletionSource()
    {
        Task = new Task();
    }

    public Task Task { get; }

    public void SetResult()
    {
        if (!TrySetResult())
            throw AlreadyCompleted();
    }

    public void SetException(Exception exception)
    {
        if (!TrySetException(exception))
            throw AlreadyCompleted();
    }

    public void SetCanceled() => SetCanceled(default);

    public void SetCanceled(CancellationToken cancellationToken)
    {
        if (!TrySetCanceled(cancellationToken))
            throw AlreadyCompleted();
    }

    public bool TrySetResult() => Task.TrySetResult();
    public bool TrySetException(Exception exception) => Task.TrySetException(exception);
    public bool TrySetCanceled() => Task.TrySetCanceled(default(CancellationToken));
    public bool TrySetCanceled(CancellationToken cancellationToken) => Task.TrySetCanceled(cancellationToken);

    internal static InvalidOperationException AlreadyCompleted() =>
        new InvalidOperationException("An attempt was made to transition a task to a final state when it had already completed.");
}

/// <summary>A task with a value, that whoever holds this completes.</summary>
public class TaskCompletionSource<TResult>
{
    public TaskCompletionSource()
    {
        Task = new Task<TResult>();
    }

    public Task<TResult> Task { get; }

    public void SetResult(TResult result)
    {
        if (!TrySetResult(result))
            throw TaskCompletionSource.AlreadyCompleted();
    }

    public void SetException(Exception exception)
    {
        if (!TrySetException(exception))
            throw TaskCompletionSource.AlreadyCompleted();
    }

    public void SetCanceled() => SetCanceled(default);

    public void SetCanceled(CancellationToken cancellationToken)
    {
        if (!TrySetCanceled(cancellationToken))
            throw TaskCompletionSource.AlreadyCompleted();
    }

    public bool TrySetResult(TResult result) => Task.TrySetResult(result);
    public bool TrySetException(Exception exception) => Task.TrySetException(exception);
    public bool TrySetCanceled() => Task.TrySetCanceled(default(CancellationToken));
    public bool TrySetCanceled(CancellationToken cancellationToken) => Task.TrySetCanceled(cancellationToken);
}
