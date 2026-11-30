using System;
using System.Threading.Tasks;
using Csos.Kernel.Tasks;

namespace Csos.Kernel.Threading;

/// <summary>Blocking a thread until a task has completed: how a thread waits for the event loop's async code.</summary>
internal static class TaskWaiting
{
    /// <summary>
    /// Blocks until the task has completed, then throws why it failed, if it did (its Result is
    /// there once it returns). Not on the event loop's thread, whose loop completes the task: it
    /// awaits it instead.
    /// </summary>
    public static void Wait(this Task task)
    {
        if (task == null)
            throw new ArgumentNullException(nameof(task));
        if (!task.IsCompleted)
        {
            if (EventLoop.IsLoopThread)
                throw new InvalidOperationException("the event loop's thread can't block on a task: await it, or EventLoop.Run it");
            // Tasks belong to the loop, so it's the loop that says when it's done.
            var completed = new ManualResetEvent(false);
            EventLoop.Post(() => task.GetAwaiter().OnCompleted(completed.Set));
            completed.Wait();
        }
        task.GetAwaiter().GetResult();
    }

    /// <summary>
    /// From a thread other than the event loop's: starts the async work on the loop (where it
    /// belongs), and blocks until it's done; throws why it failed, if it did.
    /// </summary>
    public static void RunOnLoop(Func<Task> work) => StartOnLoop(work).Wait();

    /// <summary>From a thread other than the event loop's: starts the async work on the loop, and blocks until it's done; returns its result.</summary>
    public static T RunOnLoop<T>(Func<Task<T>> work)
    {
        var task = StartOnLoop(work);
        task.Wait();
        return task.Result;
    }

    private static TTask StartOnLoop<TTask>(Func<TTask> work) where TTask : Task
    {
        if (work == null)
            throw new ArgumentNullException(nameof(work));
        if (EventLoop.IsLoopThread)
            throw new InvalidOperationException("the event loop's thread can't block on a task: await it");
        TTask task = null;
        Exception failure = null;
        var started = new ManualResetEvent(false);
        EventLoop.Post(() =>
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
