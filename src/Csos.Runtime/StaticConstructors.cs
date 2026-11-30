using System.Threading;

namespace Csos.Runtime;

/// <summary>
/// Runs each type's static constructor once, however many threads race to use the type first:
/// the first runs it, and the others wait until it has. As in .NET, the thread running it that
/// uses the type again (the constructor, directly or not, uses its own type's statics) doesn't
/// wait, but sees the statics as they are so far.
/// </summary>
/// <remarks>
/// <para>
/// csosc gives each type with a static constructor a state word, and checks it before the
/// type's statics are used: when it isn't <see cref="Ran"/>, the check calls Run. The state is
/// <see cref="NotRun"/>, Ran, or the token of the thread running the constructor.
/// </para>
/// <para>
/// Threads are the kernel's to tell apart and to block, so it gives hooks for both; without
/// them, there's one thread. A constructor that throws counts as run (the exception goes on to
/// whatever used the type). Two threads each running a constructor that uses the other's type
/// deadlock (.NET lets one of them through).
/// </para>
/// </remarks>
public static unsafe class StaticConstructors
{
    /// <summary>The constructor hasn't started.</summary>
    public const nint NotRun = 0;

    /// <summary>The constructor has finished.</summary>
    public const nint Ran = 1;

    // The token of a thread when there's no hook to tell threads apart.
    private const nint OnlyThread = 2;

    private static delegate*<nint> _currentThread;
    private static delegate*<void> _wait;

    /// <summary>
    /// Gives the hooks to tell threads apart and to wait: currentThread returns a token for the
    /// running thread, which no other has, and isn't NotRun or Ran; wait blocks it for a while, for
    /// another thread to finish running a constructor.
    /// </summary>
    public static void SetThreadHooks(delegate*<nint> currentThread, delegate*<void> wait)
    {
        _currentThread = currentThread;
        _wait = wait;
    }

    /// <summary>csosc's: runs the constructor, unless another thread has or is (then waits for it), or this thread is.</summary>
    internal static void Run(nint* state, delegate*<void> constructor)
    {
        nint self = _currentThread != null ? _currentThread() : OnlyThread;
        while (true)
        {
            nint seen = Interlocked.CompareExchange(ref *state, self, NotRun);
            if (seen == NotRun)
                break;
            if (seen == Ran || seen == self)
                return;
            if (_wait != null)
                _wait();
        }
        try
        {
            constructor();
        }
        finally
        {
            Volatile.Write(ref *state, Ran);
        }
    }
}
