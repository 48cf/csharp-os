using System;
using System.Threading.Tasks;
using Csos.Kernel.Tasks;

namespace Csos.Kernel.Threading;

/// <summary>Blocking a thread until a task has completed: how a thread waits for an event loop's async code.</summary>
internal static class TaskWaiting
{
    /// <summary>
    /// Blocks until the task, which belongs to the loop (the main one, if null), has completed;
    /// then throws why it failed, if it did (its Result is there once it returns). Not on a loop's
    /// thread, which can't block on a task: it awaits it instead.
    /// </summary>
    public static void Wait(this Task task, EventLoop loop = null)
    {
        if (task == null)
            throw new ArgumentNullException(nameof(task));
        if (!task.IsCompleted)
        {
            ThrowIfOnLoop();
            // Tasks belong to their loop, so it's the loop that says when it's done.
            var completed = new ManualResetEvent(false);
            (loop ?? EventLoop.Main).Post(() => task.GetAwaiter().OnCompleted(completed.Set));
            completed.Wait();
        }
        task.GetAwaiter().GetResult();
    }

    /// <summary>
    /// From a thread that isn't a loop's: starts the async work on the loop (the main one, if
    /// null), where it belongs, and blocks until it's done; throws why it failed, if it did.
    /// </summary>
    public static void RunOnLoop(Func<Task> work, EventLoop loop = null)
    {
        loop ??= EventLoop.Main;
        StartOnLoop(work, loop).Wait(loop);
    }

    /// <summary>From a thread that isn't a loop's: starts the async work on the loop (the main one, if null), and blocks until it's done; returns its result.</summary>
    public static T RunOnLoop<T>(Func<Task<T>> work, EventLoop loop = null)
    {
        loop ??= EventLoop.Main;
        var task = StartOnLoop(work, loop);
        task.Wait(loop);
        return task.Result;
    }

    private static void ThrowIfOnLoop()
    {
        var current = EventLoop.Current;
        if (current != null)
            throw new InvalidOperationException($"{current}'s thread can't block on a task: await it, or run the loop until it completes");
    }

    private static TTask StartOnLoop<TTask>(Func<TTask> work, EventLoop loop) where TTask : Task
    {
        if (work == null)
            throw new ArgumentNullException(nameof(work));
        ThrowIfOnLoop();
        TTask task = null;
        Exception failure = null;
        var started = new ManualResetEvent(false);
        loop.Post(() =>
        {
            try
            {
                task = work();
            }
            catch (Exception e)
            {
                failure = e;
            }
            started.Set();
        });
        started.Wait();
        if (failure != null)
            throw failure;
        return task;
    }
}
