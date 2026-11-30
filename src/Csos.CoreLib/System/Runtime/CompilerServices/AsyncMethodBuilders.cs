using System.Threading;
using System.Threading.Tasks;

namespace System.Runtime.CompilerServices;

/// <summary>
/// An async method, as Roslyn compiles it: a state machine (a struct, or a class in debug
/// builds) whose MoveNext runs the method from one await to the next.
/// </summary>
public interface IAsyncStateMachine
{
    void MoveNext();
    void SetStateMachine(IAsyncStateMachine stateMachine);
}

/// <summary>
/// What the three builders share: starting the state machine, and having it moved on when
/// what it awaits finishes.
/// </summary>
/// <remarks>
/// The state machine starts on the async method's caller's stack. The first time it awaits
/// something unfinished it has to outlive that frame, so it's boxed. The builder lives inside
/// the state machine and is copied into the box with it, so whatever the copies must share
/// (the task) has to exist before boxing; and the box's own builder gets its MoveNext through
/// SetStateMachine, which Roslyn has the state machine pass on to it.
/// </remarks>
internal struct AsyncMethodBuilderCore
{
    // The boxed state machine's MoveNext, once there's a box.
    private Action _moveNext;

    public static void Start<TStateMachine>(ref TStateMachine stateMachine) where TStateMachine : IAsyncStateMachine
    {
        if (stateMachine == null)
            throw new ArgumentNullException(nameof(stateMachine));
        stateMachine.MoveNext();
    }

    public void SetStateMachine(IAsyncStateMachine stateMachine)
    {
        if (stateMachine == null)
            throw new ArgumentNullException(nameof(stateMachine));
        _moveNext ??= stateMachine.MoveNext;
    }

    /// <summary>The state machine's MoveNext, as a continuation: boxing it the first time. Whatever the box must share must exist by now.</summary>
    public Action GetMoveNext<TStateMachine>(ref TStateMachine stateMachine) where TStateMachine : IAsyncStateMachine
    {
        if (_moveNext != null)
            return _moveNext;
        // For a class this is the same object, and this builder is the one in it.
        IAsyncStateMachine boxed = stateMachine;
        _moveNext = boxed.MoveNext;
        boxed.SetStateMachine(boxed);
        return _moveNext;
    }
}

/// <summary>What an async method returning Task is built with.</summary>
public struct AsyncTaskMethodBuilder
{
    private AsyncMethodBuilderCore _core;
    private Task _task;

    public static AsyncTaskMethodBuilder Create() => default;

    public Task Task => _task ??= new Task();

    public void Start<TStateMachine>(ref TStateMachine stateMachine) where TStateMachine : IAsyncStateMachine =>
        AsyncMethodBuilderCore.Start(ref stateMachine);

    public void SetStateMachine(IAsyncStateMachine stateMachine) => _core.SetStateMachine(stateMachine);

    public void AwaitOnCompleted<TAwaiter, TStateMachine>(ref TAwaiter awaiter, ref TStateMachine stateMachine)
        where TAwaiter : INotifyCompletion where TStateMachine : IAsyncStateMachine
    {
        _ = Task;
        awaiter.OnCompleted(_core.GetMoveNext(ref stateMachine));
    }

    public void AwaitUnsafeOnCompleted<TAwaiter, TStateMachine>(ref TAwaiter awaiter, ref TStateMachine stateMachine)
        where TAwaiter : ICriticalNotifyCompletion where TStateMachine : IAsyncStateMachine
    {
        _ = Task;
        awaiter.UnsafeOnCompleted(_core.GetMoveNext(ref stateMachine));
    }

    public void SetResult()
    {
        // Finished without ever waiting: nobody has asked for the task yet, so any completed one will do.
        if (_task == null)
            _task = Task.CompletedTask;
        else
            _task.TrySetResult();
    }

    public void SetException(Exception exception) => Task.TrySetExceptionFromAsyncMethod(exception);
}

/// <summary>What an async method returning Task&lt;TResult&gt; is built with.</summary>
public struct AsyncTaskMethodBuilder<TResult>
{
    private AsyncMethodBuilderCore _core;
    private Task<TResult> _task;

    public static AsyncTaskMethodBuilder<TResult> Create() => default;

    public Task<TResult> Task => _task ??= new Task<TResult>();

    public void Start<TStateMachine>(ref TStateMachine stateMachine) where TStateMachine : IAsyncStateMachine =>
        AsyncMethodBuilderCore.Start(ref stateMachine);

    public void SetStateMachine(IAsyncStateMachine stateMachine) => _core.SetStateMachine(stateMachine);

    public void AwaitOnCompleted<TAwaiter, TStateMachine>(ref TAwaiter awaiter, ref TStateMachine stateMachine)
        where TAwaiter : INotifyCompletion where TStateMachine : IAsyncStateMachine
    {
        _ = Task;
        awaiter.OnCompleted(_core.GetMoveNext(ref stateMachine));
    }

    public void AwaitUnsafeOnCompleted<TAwaiter, TStateMachine>(ref TAwaiter awaiter, ref TStateMachine stateMachine)
        where TAwaiter : ICriticalNotifyCompletion where TStateMachine : IAsyncStateMachine
    {
        _ = Task;
        awaiter.UnsafeOnCompleted(_core.GetMoveNext(ref stateMachine));
    }

    public void SetResult(TResult result) => Task.TrySetResult(result);

    public void SetException(Exception exception) => Task.TrySetExceptionFromAsyncMethod(exception);
}

/// <summary>
/// What an async void method is built with. Nothing can await one, so an exception it doesn't
/// catch is thrown again: posted to SynchronizationContext.Current, or, with none, thrown
/// from wherever the method was moved on from.
/// </summary>
public struct AsyncVoidMethodBuilder
{
    private AsyncMethodBuilderCore _core;

    public static AsyncVoidMethodBuilder Create() => default;

    public void Start<TStateMachine>(ref TStateMachine stateMachine) where TStateMachine : IAsyncStateMachine =>
        AsyncMethodBuilderCore.Start(ref stateMachine);

    public void SetStateMachine(IAsyncStateMachine stateMachine) => _core.SetStateMachine(stateMachine);

    public void AwaitOnCompleted<TAwaiter, TStateMachine>(ref TAwaiter awaiter, ref TStateMachine stateMachine)
        where TAwaiter : INotifyCompletion where TStateMachine : IAsyncStateMachine =>
        awaiter.OnCompleted(_core.GetMoveNext(ref stateMachine));

    public void AwaitUnsafeOnCompleted<TAwaiter, TStateMachine>(ref TAwaiter awaiter, ref TStateMachine stateMachine)
        where TAwaiter : ICriticalNotifyCompletion where TStateMachine : IAsyncStateMachine =>
        awaiter.UnsafeOnCompleted(_core.GetMoveNext(ref stateMachine));

    public void SetResult()
    {
    }

    public void SetException(Exception exception)
    {
        if (exception == null)
            throw new ArgumentNullException(nameof(exception));
        var context = SynchronizationContext.Current;
        if (context == null)
            throw exception;
        context.Post(state => throw (Exception)state, exception);
    }
}
