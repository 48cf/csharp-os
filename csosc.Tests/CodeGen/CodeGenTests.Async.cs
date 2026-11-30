namespace Csosc.Tests.CodeGen;

/// <summary>async and await: tasks, the method builders Roslyn's state machines call, and awaiters.</summary>
public partial class CodeGenTests
{
    [Fact]
    public void AsyncMethodsThatDontWaitCompleteAtOnce() => AssertChecks("""
        Add(2, 3).IsCompletedSuccessfully && Add(2, 3).Result == 5,
        Nothing().IsCompletedSuccessfully && Nothing().Status == TaskStatus.RanToCompletion,
        Chain(10).Result == 10 + 10 * 2,
        Task.FromResult("x").Result == "x",
        """, """
        static async Task<int> Add(int a, int b) => a + b;
        static async Task Nothing() { await Task.CompletedTask; }
        static async Task<int> Chain(int n)
        {
            int doubled = await Add(n, n);
            await Nothing();
            return n + await Add(doubled, 0);
        }
        """);

    [Fact]
    public void AwaitWaitsForTheTaskAndKeepsTheLocals() => AssertChecks("""
        TwoLayers(),
        ManyAwaitsInALoop(),
        TwoAwaitersOfOneTask(),
        """, """
        // A value from a source nobody has completed yet, through two async methods.
        static bool TwoLayers()
        {
            var source = new TaskCompletionSource<int>();
            Task<string> outer = Outer(source.Task, "n=");
            bool waiting = !outer.IsCompleted;
            source.SetResult(42);
            return waiting && outer.IsCompletedSuccessfully && outer.Result == "n=43";
        }
        static async Task<string> Outer(Task<int> value, string prefix) => prefix + await Inner(value);
        static async Task<int> Inner(Task<int> value) => await value + 1;

        // Each iteration waits on its own source: the loop's locals have to survive every wait.
        static bool ManyAwaitsInALoop()
        {
            var sources = new List<TaskCompletionSource<int>>();
            Task<long> sum = Sum(sources, 100);
            int steps = 0;
            while (sources.Count > steps)
            {
                sources[steps].SetResult(steps);
                steps++;
            }
            return steps == 100 && sum.Result == 99 * 100 / 2 + 100 * 1000;
        }
        static async Task<long> Sum(List<TaskCompletionSource<int>> sources, int count)
        {
            long total = 0;
            for (int i = 0; i < count; i++)
            {
                var source = new TaskCompletionSource<int>();
                sources.Add(source);
                int extra = 1000;
                total += await source.Task + extra;
            }
            return total;
        }

        static bool TwoAwaitersOfOneTask()
        {
            var source = new TaskCompletionSource();
            var log = new List<string>();
            Task a = Log(source.Task, log, "a"), b = Log(source.Task, log, "b");
            bool waiting = log.Count == 0;
            source.SetResult();
            return waiting && a.IsCompleted && b.IsCompleted && log.Count == 2 && log[0] == "a" && log[1] == "b";
        }
        static async Task Log(Task task, List<string> log, string name)
        {
            await task;
            log.Add(name);
        }
        """);

    [Fact]
    public void AsyncExceptionsFaultTheTaskAndAwaitThrowsThem() => AssertChecks("""
        Throws(true).IsFaulted && Throws(false).Result == 1,
        CatchesAcrossAwait().Result == "caught: late",
        FinallyRunsAcrossAwait(),
        CanceledSource(),
        """, """
        static async Task<int> Throws(bool really)
        {
            if (really)
                throw new System.InvalidOperationException("now");
            return 1;
        }

        static async Task<string> CatchesAcrossAwait()
        {
            var source = new TaskCompletionSource<int>();
            Task<int> late = Late(source.Task);
            source.SetException(new System.InvalidOperationException("late"));
            try
            {
                await late;
                return "not caught";
            }
            catch (System.InvalidOperationException e)
            {
                return "caught: " + e.Message;
            }
        }
        static async Task<int> Late(Task<int> value) => await value;

        static bool FinallyRunsAcrossAwait()
        {
            var source = new TaskCompletionSource();
            var log = new List<string>();
            Task task = WithFinally(source.Task, log);
            bool waiting = log.Count == 1;
            source.SetException(new System.ArgumentException("boom"));
            return waiting && task.IsFaulted && log.Count == 3 && log[1] == "finally" && log[2] == "boom";
        }
        static async Task WithFinally(Task task, List<string> log)
        {
            try
            {
                try
                {
                    log.Add("started");
                    await task;
                    log.Add("not reached");
                }
                finally
                {
                    log.Add("finally");
                }
            }
            catch (System.ArgumentException e)
            {
                log.Add(e.Message);
                throw;
            }
        }

        static bool CanceledSource()
        {
            var source = new TaskCompletionSource<int>();
            Task<string> task = Describe(source.Task);
            source.SetCanceled();
            return source.Task.IsCanceled && task.Result == "canceled" && !source.TrySetResult(1);
        }
        static async Task<string> Describe(Task<int> task)
        {
            try { return "got " + await task; }
            catch (TaskCanceledException) { return "canceled"; }
        }
        """);

    [Fact]
    public void WhenAllAndWhenAny() => AssertChecks("""
        All(),
        AllFaults(),
        Any(),
        """, """
        static bool All()
        {
            var a = new TaskCompletionSource<int>();
            var b = new TaskCompletionSource<int>();
            Task<int[]> both = Task.WhenAll(a.Task, b.Task);
            b.SetResult(2);
            bool waiting = !both.IsCompleted;
            a.SetResult(1);
            return waiting && both.Result.Length == 2 && both.Result[0] == 1 && both.Result[1] == 2
                && Task.WhenAll().IsCompletedSuccessfully;
        }

        static bool AllFaults()
        {
            var a = new TaskCompletionSource();
            var b = new TaskCompletionSource();
            Task all = Task.WhenAll(a.Task, b.Task);
            a.SetException(new System.InvalidOperationException("first"));
            bool waiting = !all.IsCompleted;
            b.SetResult();
            return waiting && all.IsFaulted;
        }

        static bool Any()
        {
            var a = new TaskCompletionSource();
            var b = new TaskCompletionSource();
            Task<Task> first = Task.WhenAny(a.Task, b.Task);
            b.SetResult();
            a.SetResult();
            return first.Result == b.Task;
        }
        """);

    [Fact]
    public void YieldAndAsyncVoidUseTheSynchronizationContext() => AssertChecks("""
        Loop(),
        """, """
        // A context that queues what's posted, and a loop that runs it: the way the kernel's event loop works.
        sealed class QueueContext : SynchronizationContext
        {
            public readonly List<(SendOrPostCallback Callback, object State)> Queue = new();
            public override void Post(SendOrPostCallback d, object state) => Queue.Add((d, state));

            public int RunAll()
            {
                int ran = 0;
                while (Queue.Count > 0)
                {
                    var (callback, state) = Queue[0];
                    Queue.RemoveAt(0);
                    try { callback(state); }
                    catch (System.InvalidOperationException) { Errors++; }
                    ran++;
                }
                return ran;
            }

            public int Errors;
        }

        // (Set in Loop: Program's static constructor would run before there's a heap.)
        static List<string> s_log;

        static bool Loop()
        {
            s_log = new List<string>();
            var context = new QueueContext();
            SynchronizationContext.SetSynchronizationContext(context);
            Task task = Steps("a", 3);
            Fire();
            bool waiting = !task.IsCompleted && s_log.Count == 2;
            int ran = context.RunAll();
            SynchronizationContext.SetSynchronizationContext(null);
            // a's three yields, fire's yield, and fire's exception, which it posted to the context.
            return waiting && task.IsCompletedSuccessfully && ran == 5 && context.Errors == 1
                && string.Join(",", s_log.ToArray()) == "a0,fire,a1,a2,a3";
        }

        static async Task Steps(string name, int count)
        {
            for (int i = 0; i < count; i++)
            {
                s_log.Add(name + i);
                await Task.Yield();
            }
            s_log.Add(name + count);
        }

        static async void Fire()
        {
            s_log.Add("fire");
            await Task.Yield();
            throw new System.InvalidOperationException("from async void");
        }
        """);

    [Fact]
    public void CancellationTokens() => AssertChecks("""
        Callbacks(),
        Linked(),
        CanceledAsyncMethod(),
        CancelingAWait(),
        !CancellationToken.None.CanBeCanceled && !CancellationToken.None.IsCancellationRequested,
        """, """
        static bool Callbacks()
        {
            var source = new CancellationTokenSource();
            var token = source.Token;
            var log = new List<string>();
            token.Register(() => log.Add("first"));
            var second = token.Register(state => log.Add((string)state), "second");
            token.Register(() => log.Add("third"));
            second.Dispose();
            bool before = !token.IsCancellationRequested && token.CanBeCanceled && log.Count == 0;
            source.Cancel();
            source.Cancel();
            token.Register(() => log.Add("late"));
            bool threw = false;
            try { token.ThrowIfCancellationRequested(); }
            catch (System.OperationCanceledException e) { threw = e.CancellationToken == token; }
            return before && threw && token.IsCancellationRequested
                && string.Join(",", log.ToArray()) == "third,first,late";
        }

        static bool Linked()
        {
            var a = new CancellationTokenSource();
            var b = new CancellationTokenSource();
            var linked = CancellationTokenSource.CreateLinkedTokenSource(a.Token, b.Token);
            b.Cancel();
            bool followed = linked.IsCancellationRequested;
            var c = new CancellationTokenSource();
            var unlinked = CancellationTokenSource.CreateLinkedTokenSource(c.Token);
            unlinked.Dispose();
            c.Cancel();
            return followed && !a.IsCancellationRequested && !unlinked.IsCancellationRequested;
        }

        // An async method that throws OperationCanceledException is canceled, not faulted.
        static bool CanceledAsyncMethod()
        {
            var source = new CancellationTokenSource();
            var gate = new TaskCompletionSource();
            Task<int> task = Work(gate.Task, source.Token);
            source.Cancel();
            gate.SetResult();
            Task<string> described = Describe(task);
            return task.IsCanceled && !task.IsFaulted && described.Result == "canceled by the token";
        }
        static async Task<int> Work(Task gate, CancellationToken token)
        {
            await gate;
            token.ThrowIfCancellationRequested();
            return 1;
        }
        static async Task<string> Describe(Task<int> task)
        {
            try { return "got " + await task; }
            catch (System.OperationCanceledException e) { return e.CancellationToken.IsCancellationRequested ? "canceled by the token" : "canceled"; }
        }

        // A wait for something that never comes, given up on by canceling its token.
        static bool CancelingAWait()
        {
            var source = new CancellationTokenSource();
            var never = new TaskCompletionSource<int>();
            Task<int> wait = WaitFor(never, source.Token);
            bool waiting = !wait.IsCompleted;
            source.Cancel();
            return waiting && wait.IsCanceled;
        }
        static Task<int> WaitFor(TaskCompletionSource<int> source, CancellationToken token)
        {
            token.Register(() => source.TrySetCanceled(token));
            return source.Task;
        }
        """);
}
