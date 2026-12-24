using Factory.Harness.Sandbox;

namespace Factory.Harness;

/// The checks an agent can ask for mid-turn. Parts run side by side under one shared budget (about 3 seconds of checking): a part
/// that does not finish is named as not run and left to the verify gate, so a slow check never holds the turn (and the
/// prompt cache) while the agent waits. Findings are one line each, as verify words them.
/// Time spent getting a sandbox ready (SetupWatch) is not checking time, so it does not use the budget; it has its own limit,
/// and a part that is still waiting for the setup at that limit is not run either.
public static class FastCheck
{
    public static readonly TimeSpan DefaultBudget = TimeSpan.FromSeconds(3);

    /// The most setup (container start, package restore) one check waits for before the cache-lifetime reason applies and it gives up.
    public static readonly TimeSpan DefaultSetupLimit = TimeSpan.FromSeconds(60);

    public sealed record Part(string Name, Func<CancellationToken, Task<IReadOnlyList<string>>> Run);

    public static async Task<string> RunAsync(IEnumerable<Part> parts, TimeSpan budget, CancellationToken ct, TimeSpan? setupLimit = null, bool reuseRestore = false)
    {
        var limit = setupLimit ?? DefaultSetupLimit;
        var watch = new SetupWatch { ReuseRestore = reuseRestore };
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var runs = new List<(string Name, Task<(IReadOnlyList<string> Lines, string? Note)> Task)>();
        using (SetupWatch.Use(watch))
            foreach (var part in parts)
                runs.Add((part.Name, Task.Run(async () =>
                {
                    try { return (Lines: (IReadOnlyList<string>)await part.Run(deadline.Token), Note: (string?)null); }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return ([], null); } // the caller's deadline; named below
                    catch (Exception e) when (e is not OperationCanceledException) { return ([], $"not run: {part.Name} failed ({e.Message})"); }
                }, CancellationToken.None)));

        // The budget runs while nothing is being set up: setup time is taken off it. Polled, because the two clocks are not one timer.
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        var all = Task.WhenAll(runs.Select(r => r.Task));
        string? overWhy = null;
        while (!all.IsCompleted)
        {
            await Task.WhenAny(all, Task.Delay(TimeSpan.FromMilliseconds(25), ct));
            ct.ThrowIfCancellationRequested();
            var setup = watch.Total;
            var checking = System.Diagnostics.Stopwatch.GetElapsedTime(started) - setup;
            if (setup >= limit) overWhy = "setup";
            else if (checking >= budget) overWhy = "check";
            if (overWhy is not null) break;
        }
        ct.ThrowIfCancellationRequested();
        var finished = runs.Select(r => r.Task.IsCompleted).ToList(); // before the cancel below: a part cancelled now did not finish in time
        if (overWhy is not null) deadline.Cancel(); // parts that listen stop; the rest are left behind, and their outcome is not awaited

        var lines = new List<string>();
        var notRun = new List<string>();
        for (var i = 0; i < runs.Count; i++)
        {
            if (!finished[i])
            {
                notRun.Add(Over(runs[i].Name, budget, limit, overWhy!));
                _ = runs[i].Task.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
                continue;
            }
            var (l, note) = await runs[i].Task;
            lines.AddRange(l);
            if (note is not null) notRun.Add(note);
        }
        if (lines.Count == 0 && notRun.Count == 0) return "no findings";
        return string.Join("\n", lines.Concat(notRun));
    }

    private static string Over(string name, TimeSpan budget, TimeSpan setupLimit, string why) =>
        (why == "setup"
            ? $"not run: {name} was still being set up after {setupLimit.TotalSeconds:0.#} s; "
            : $"not run: {name} took more than {budget.TotalSeconds:0.#} s of checking; ")
        + "verify runs it after declare_done. Calling check_quality again will not help: call declare_done.";
}
