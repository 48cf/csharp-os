using System;
using System.Threading;
using System.Threading.Tasks;
using Csos.Kernel.Processors;
using Csos.Kernel.Tasks;
using Csos.Kernel.Threading;
using Csos.Runtime;

namespace Csos.Kernel;

// Checks of the kernel's threads at boot: apart from the rest of Program, which is unsafe, since await isn't allowed in unsafe code.
internal static partial class Program
{
    /// <summary>A type whose static constructor takes a while, which threads race to use.</summary>
    private static class SlowlyInitialized
    {
        public static int Runs;
        public static readonly int Value = Initialize();

        private static int Initialize()
        {
            Runs++;
            KernelThread.Sleep(20);
            return 42;
        }
    }

    /// <summary>A count one thread keeps and another watches.</summary>
    private sealed class Counter
    {
        public long Count;
        // Which processors (by Id, as bits) the thread counting has run on.
        public ulong Processors;
    }

    /// <summary>
    /// Checks threads work, at boot: that threads which never block are preempted, taking turns
    /// (and keep what only their stacks refer to through collections meanwhile); that a mutex
    /// keeps threads that yield inside it out of each other's way; that sleeping takes as long as
    /// it should; that a thread can wait for async work on the event loop; and that threads racing
    /// to a static constructor run it once, all seeing what it did. Stops the kernel if one doesn't
    /// hold.
    /// </summary>
    private static async Task CheckThreadsAsync()
    {
        ulong switches = Scheduler.Switches;

        // Two threads that never block, for a tenth of a second: each must see the other's count
        // change while it runs, which only happens if they're preempted.
        var first = new Counter();
        var second = new Counter();
        long firstSaw = 0, secondSaw = 0;
        ulong end = Clock.Now + Clock.FromMilliseconds(100);
        await Task.WhenAll(
            RunThread("spinner 1", () => firstSaw = Spin(first, second, end, 1)),
            RunThread("spinner 2", () => secondSaw = Spin(second, first, end, 2)));
        if (firstSaw == 0 || secondSaw == 0)
            Panic.Halt($"threads: threads that never block weren't preempted (they saw each other's counts change {firstSaw} and {secondSaw} times)");
        // With several processors running threads, the two spread across them.
        int scheduling = 0;
        for (int i = 0; i < Processor.All.Count; i++)
            scheduling += Processor.All[i].IsScheduling ? 1 : 0;
        int processorsUsed = BitCount(first.Processors | second.Processors);
        if (scheduling > 1 && processorsUsed < 2)
            Panic.Halt($"threads: {scheduling} processors run threads, but two busy ones only ever ran on one");

        // Threads that yield between reading the count and writing it back, so it's lost without the mutex.
        var mutex = new Mutex();
        var shared = new Counter();
        const int threads = 4, increments = 100;
        var incrementers = new Task[threads];
        for (int i = 0; i < threads; i++)
        {
            incrementers[i] = RunThread($"incrementer {i}", () =>
            {
                for (int n = 0; n < increments; n++)
                {
                    using var _ = mutex.Lock();
                    long count = shared.Count;
                    KernelThread.Yield();
                    shared.Count = count + 1;
                }
            });
        }
        await Task.WhenAll(incrementers);
        if (shared.Count != threads * increments)
            Panic.Halt($"threads: the mutex let threads in together: they counted to {shared.Count}, not {threads * increments}");

        // Sleeping, and waiting for a delay on the loop, each for 30 ms.
        ulong slept = 0, waited = 0;
        await RunThread("sleeper", () =>
        {
            ulong start = Clock.Milliseconds;
            KernelThread.Sleep(30);
            slept = Clock.Milliseconds - start;
            start = Clock.Milliseconds;
            TaskWaiting.RunOnLoop(() => Clock.Delay(30));
            waited = Clock.Milliseconds - start;
        });
        if (slept < 30 || waited < 30)
            Panic.Halt($"threads: 30 ms took {slept} ms asleep, and {waited} ms waiting for a delay");

        // With preemption disabled, a thread runs on, with another ready (on one processor, where
        // nothing else can run that one meanwhile); once it's enabled again, the other gets its turn.
        if (scheduling == 1)
        {
            var spun = new Counter();
            bool stop = false;
            long whileDisabled = -1, afterwards = -1;
            await Task.WhenAll(
                RunThread("spinner", () =>
                {
                    while (!Volatile.Read(ref stop))
                        Volatile.Write(ref spun.Count, Volatile.Read(ref spun.Count) + 1);
                }),
                RunThread("unpreemptible", () =>
                {
                    KernelThread.Sleep(20);
                    using (Preemption.Disable())
                    {
                        long before = Volatile.Read(ref spun.Count);
                        WaitMilliseconds(50);
                        whileDisabled = Volatile.Read(ref spun.Count) - before;
                    }
                    long after = Volatile.Read(ref spun.Count);
                    WaitMilliseconds(50);
                    afterwards = Volatile.Read(ref spun.Count) - after;
                    Volatile.Write(ref stop, true);
                }));
            if (whileDisabled != 0 || afterwards <= 0)
                Panic.Halt($"threads: with preemption disabled, another thread counted {whileDisabled}, and {afterwards} after");
        }

        // Two threads using a type whose static constructor sleeps: the second must wait for the first.
        int firstValue = 0, secondValue = 0;
        await Task.WhenAll(
            RunThread("initializer 1", () => firstValue = SlowlyInitialized.Value),
            RunThread("initializer 2", () => secondValue = SlowlyInitialized.Value));
        if (firstValue != 42 || secondValue != 42 || SlowlyInitialized.Runs != 1)
            Panic.Halt($"threads: a static constructor ran {SlowlyInitialized.Runs} times, and its threads saw {firstValue} and {secondValue}");

        Log.WriteLine($"csos: threads ok: {Scheduler.Switches - switches} switches, on {processorsUsed} of {scheduling} processors; 30 ms took {slept} ms asleep, {waited} ms waiting for a delay");
    }

    /// <summary>
    /// Counts in mine until the time comes, and returns how many times it saw the other count
    /// change meanwhile; collects garbage now and then, and checks what only its stack refers to
    /// survives.
    /// </summary>
    private static long Spin(Counter mine, Counter other, ulong end, int id)
    {
        var kept = new int[64];
        for (int i = 0; i < kept.Length; i++)
            kept[i] = id * 1000 + i;
        long seen = Volatile.Read(ref other.Count), changes = 0;
        while (Clock.Now < end)
        {
            long count = Volatile.Read(ref mine.Count) + 1;
            Volatile.Write(ref mine.Count, count);
            mine.Processors |= 1UL << Processor.Current.Id;
            long now = Volatile.Read(ref other.Count);
            if (now != seen)
            {
                changes++;
                seen = now;
            }
            _ = new byte[48];
            if (count % 4096 == 0)
                GC.Collect();
        }
        for (int i = 0; i < kept.Length; i++)
        {
            if (kept[i] != id * 1000 + i)
                Panic.Halt($"threads: an array only a thread's stack referred to was collected ({kept[i]} where {id * 1000 + i} was)");
        }
        return changes;
    }

    private static int BitCount(ulong bits)
    {
        int count = 0;
        for (; bits != 0; bits &= bits - 1)
            count++;
        return count;
    }

    /// <summary>Waits busily (without blocking) for the milliseconds.</summary>
    private static void WaitMilliseconds(ulong milliseconds)
    {
        ulong end = Clock.Now + Clock.FromMilliseconds(milliseconds);
        while (Clock.Now < end)
        {
        }
    }

    /// <summary>Runs the action on a thread of its own; the task completes, on the loop, once it's returned.</summary>
    private static Task RunThread(string name, Action action)
    {
        var done = new TaskCompletionSource();
        new KernelThread(() =>
        {
            action();
            EventLoop.Main.Post(() => done.SetResult());
        }, name).Start();
        return done.Task;
    }
}
