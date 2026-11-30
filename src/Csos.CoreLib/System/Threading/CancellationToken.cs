using System.Collections.Generic;

namespace System.Threading;

/// <summary>
/// Asks for work to stop: whoever holds the source cancels it, and the work checks its token,
/// or registers something to run when it's canceled.
/// </summary>
/// <remarks>
/// Not thread-safe, like tasks: cancel where the work runs (the kernel's event loop), not from
/// an interrupt handler. Callbacks run inside Cancel, newest first.
/// </remarks>
public sealed class CancellationTokenSource : IDisposable
{
    private bool _canceled;
    private bool _disposed;
    // Registered callbacks; a slot is null once its registration is disposed.
    private List<Action> _callbacks;
    // For a linked source: its registrations with the tokens it's linked to.
    private CancellationTokenRegistration[] _links;

    public bool IsCancellationRequested => _canceled;

    public CancellationToken Token
    {
        get
        {
            ThrowIfDisposed();
            return new CancellationToken(this);
        }
    }

    /// <summary>
    /// Cancels, running every callback registered, even if some throw: then the first exception
    /// one threw is thrown again (where .NET would throw an AggregateException of them all).
    /// </summary>
    public void Cancel()
    {
        ThrowIfDisposed();
        if (_canceled)
            return;
        _canceled = true;
        var callbacks = _callbacks;
        _callbacks = null;
        if (callbacks == null)
            return;
        Exception first = null;
        for (int i = callbacks.Count - 1; i >= 0; i--)
        {
            try
            {
                callbacks[i]?.Invoke();
            }
            catch (Exception e)
            {
                first ??= e;
            }
        }
        if (first != null)
            throw first;
    }

    /// <summary>A source that's canceled when any of the tokens is (or when it's canceled itself).</summary>
    public static CancellationTokenSource CreateLinkedTokenSource(params CancellationToken[] tokens)
    {
        if (tokens == null)
            throw new ArgumentNullException(nameof(tokens));
        var linked = new CancellationTokenSource();
        linked._links = new CancellationTokenRegistration[tokens.Length];
        for (int i = 0; i < tokens.Length && !linked._canceled; i++)
            linked._links[i] = tokens[i].Register(linked.Cancel);
        return linked;
    }

    /// <summary>Drops the callbacks, and unlinks a linked source from its tokens. The source can't be used after.</summary>
    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _callbacks = null;
        if (_links != null)
        {
            foreach (var link in _links)
                link.Dispose();
            _links = null;
        }
    }

    internal CancellationTokenRegistration Register(Action callback)
    {
        if (callback == null)
            throw new ArgumentNullException(nameof(callback));
        if (_canceled)
        {
            callback();
            return default;
        }
        if (_disposed)
            return default;
        _callbacks ??= new List<Action>();
        _callbacks.Add(callback);
        return new CancellationTokenRegistration(this, callback);
    }

    internal void Unregister(Action callback)
    {
        var callbacks = _callbacks;
        if (callbacks == null)
            return;
        for (int i = 0; i < callbacks.Count; i++)
        {
            if ((object)callbacks[i] == callback)
            {
                callbacks[i] = null;
                return;
            }
        }
    }

    private void ThrowIfDisposed()
    {
        if (_disposed)
            throw new InvalidOperationException("The CancellationTokenSource has been disposed.");
    }
}

/// <summary>Whether work has been asked to stop: what a CancellationTokenSource hands out.</summary>
public readonly struct CancellationToken
{
    private readonly CancellationTokenSource _source;

    internal CancellationToken(CancellationTokenSource source)
    {
        _source = source;
    }

    /// <summary>A token that's never canceled.</summary>
    public static CancellationToken None => default;

    public bool IsCancellationRequested => _source != null && _source.IsCancellationRequested;

    /// <summary>Whether the token has a source, which could cancel it.</summary>
    public bool CanBeCanceled => _source != null;

    public void ThrowIfCancellationRequested()
    {
        if (IsCancellationRequested)
            throw new OperationCanceledException(this);
    }

    /// <summary>Has the callback run when the token is canceled: right away if it already is. Dispose the result to take it back.</summary>
    public CancellationTokenRegistration Register(Action callback) =>
        _source == null ? default : _source.Register(callback);

    public CancellationTokenRegistration Register(Action<object> callback, object state)
    {
        if (callback == null)
            throw new ArgumentNullException(nameof(callback));
        return Register(() => callback(state));
    }

    public bool Equals(CancellationToken other) => _source == other._source;
    public override bool Equals(object obj) => obj is CancellationToken other && Equals(other);
    public override int GetHashCode() => _source == null ? 0 : _source.GetHashCode();
    public static bool operator ==(CancellationToken left, CancellationToken right) => left.Equals(right);
    public static bool operator !=(CancellationToken left, CancellationToken right) => !left.Equals(right);
}

/// <summary>A callback registered with a token: disposing it takes it back, if it hasn't run.</summary>
public readonly struct CancellationTokenRegistration : IDisposable
{
    private readonly CancellationTokenSource _source;
    private readonly Action _callback;

    internal CancellationTokenRegistration(CancellationTokenSource source, Action callback)
    {
        _source = source;
        _callback = callback;
    }

    public CancellationToken Token => _source == null ? default : new CancellationToken(_source);

    public void Dispose() => _source?.Unregister(_callback);
}
