using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;

namespace Csos.Generators.Startup;

/// <summary>The order the startup tasks run in on each architecture, and what's wrong with them.</summary>
/// <param name="Orders">For each architecture (in Architecture's order), its tasks in order.</param>
internal sealed record StartupOrdering(
    ImmutableArray<(string Architecture, ImmutableArray<StartupMethod> Tasks)> Orders,
    ImmutableArray<Diagnostic> Diagnostics)
{
    /// <summary>
    /// Orders the tasks on each architecture: each after every task that provides a stage it
    /// requires, and otherwise by full name, so each build orders them the same. Reports
    /// methods that can't be tasks, cycles, and stages required where nothing provides them;
    /// an error found on several architectures is reported once, naming them.
    /// </summary>
    public static StartupOrdering Build(IEnumerable<StartupMethod> methods, IReadOnlyList<string> architectures)
    {
        var diagnostics = new List<Diagnostic>();
        var tasks = new List<StartupMethod>();
        foreach (var method in methods.OrderBy(m => m.FullName, StringComparer.Ordinal))
        {
            if (!method.IsTask)
                diagnostics.Add(Diagnostic.Create(StartupDiagnostics.NotATask, method.Location?.ToLocation(), method.Name));
            else if (method.Problem != null)
                diagnostics.Add(Diagnostic.Create(StartupDiagnostics.InvalidTask, method.Location?.ToLocation(), method.Name, method.Problem));
            else
                tasks.Add(method);
        }

        // Without Architecture (as in a test that doesn't define it), one order for wherever it runs.
        var names = architectures.Count > 0 ? architectures : [""];

        // Each error, and the architectures it's on, to report once.
        var errors = new Dictionary<(DiagnosticDescriptor Descriptor, SourceLocation? Location, string Task, string Detail), List<string>>();
        var errorOrder = new List<(DiagnosticDescriptor, SourceLocation?, string, string)>();
        void AddError(DiagnosticDescriptor descriptor, SourceLocation? location, string task, string detail, string architecture)
        {
            var key = (descriptor, location, task, detail);
            if (!errors.TryGetValue(key, out var on))
            {
                errors[key] = on = [];
                errorOrder.Add(key);
            }
            on.Add(architecture);
        }

        var orders = ImmutableArray.CreateBuilder<(string, ImmutableArray<StartupMethod>)>();
        foreach (var architecture in names)
        {
            var active = tasks.Where(t => t.RunsOn(architecture)).ToList();

            var providers = new Dictionary<string, List<int>>();
            for (int i = 0; i < active.Count; i++)
            {
                foreach (var stage in active[i].Provides)
                {
                    if (!providers.TryGetValue(stage.FullName, out var list))
                        providers[stage.FullName] = list = [];
                    if (!list.Contains(i))
                        list.Add(i);
                }
            }

            // edges[b][a]: the stage through which task a has to run before task b.
            var predecessors = active.Select(_ => new SortedDictionary<int, string>()).ToList();
            var successors = active.Select(_ => new SortedSet<int>()).ToList();
            for (int b = 0; b < active.Count; b++)
            {
                foreach (var stage in active[b].Requires)
                {
                    if (!providers.TryGetValue(stage.FullName, out var list))
                    {
                        AddError(StartupDiagnostics.MissingStage, stage.Location ?? active[b].Location, active[b].Name, stage.Name, architecture);
                        continue;
                    }
                    foreach (int a in list)
                    {
                        if (!predecessors[b].ContainsKey(a))
                            predecessors[b][a] = stage.Name;
                        successors[a].Add(b);
                    }
                }
            }

            // Kahn's algorithm, taking the first ready task by full name (the tasks are in that order).
            var remaining = predecessors.Select(p => p.Count).ToArray();
            var ready = new SortedSet<int>(Enumerable.Range(0, active.Count).Where(i => remaining[i] == 0));
            var order = ImmutableArray.CreateBuilder<StartupMethod>();
            var done = new bool[active.Count];
            while (ready.Count > 0)
            {
                int next = ready.Min;
                ready.Remove(next);
                done[next] = true;
                order.Add(active[next]);
                foreach (int successor in successors[next])
                {
                    if (--remaining[successor] == 0)
                        ready.Add(successor);
                }
            }

            if (order.Count < active.Count)
            {
                var cycle = FindCycle(predecessors, done);
                var path = string.Join(" → ", cycle.Select((task, i) =>
                    $"{active[task].Name} → ({predecessors[cycle[(i + 1) % cycle.Count]][task]})")) + $" → {active[cycle[0]].Name}";
                AddError(StartupDiagnostics.Cycle, active[cycle[0]].Location, active[cycle[0]].Name, path, architecture);
            }
            orders.Add((architecture, order.ToImmutable()));
        }

        foreach (var key in errorOrder)
        {
            var (descriptor, location, task, detail) = key;
            string on = OnWhich(errors[key], names);
            diagnostics.Add(descriptor == StartupDiagnostics.Cycle
                ? Diagnostic.Create(descriptor, location?.ToLocation(), on, detail)
                : Diagnostic.Create(descriptor, location?.ToLocation(), task, detail, on));
        }
        return new StartupOrdering(orders.ToImmutable(), [.. diagnostics]);
    }

    /// <summary>
    /// A cycle among the tasks that never became ready, as task indices in the order they run
    /// in, starting with the first by full name. Each of those tasks waits on another of them,
    /// so walking back through those finds one.
    /// </summary>
    private static List<int> FindCycle(List<SortedDictionary<int, string>> predecessors, bool[] done)
    {
        var walk = new List<int>();
        var seen = new Dictionary<int, int>();
        int task = Array.IndexOf(done, false);
        while (!seen.ContainsKey(task))
        {
            seen[task] = walk.Count;
            walk.Add(task);
            task = predecessors[task].Keys.First(p => !done[p]);
        }

        // Walking back, so the cycle runs the other way.
        var cycle = walk.Skip(seen[task]).Reverse().ToList();
        int first = cycle.IndexOf(cycle.Min());
        return [.. cycle.Skip(first), .. cycle.Take(first)];
    }

    /// <summary>" on X86_64 and AArch64", or nothing if the error is on every architecture.</summary>
    private static string OnWhich(List<string> on, IReadOnlyList<string> architectures)
    {
        if (on.Count == architectures.Count)
            return "";
        return on.Count == 1 ? $" on {on[0]}" : $" on {string.Join(", ", on.Take(on.Count - 1))} and {on[on.Count - 1]}";
    }
}
