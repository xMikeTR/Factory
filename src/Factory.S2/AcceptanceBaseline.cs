using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using Factory.Core;
using Factory.Harness;
using Factory.Harness.Verify;
using Microsoft.FSharp.Collections;
using Microsoft.FSharp.Core;

namespace Factory.S2;

using Core = Factory.Core.Core; // "Core" alone binds to the namespace Factory.Core from inside Factory.*

/// Which visible frozen acceptance tests already pass on the untouched base branch. Run once per run, in the background while the planner drafts,
/// on a throwaway checkout of the base with the frozen specs copied in. It never blocks and never fails a build: a baseline that could not run,
/// left no report or timed out is "unknown", said once. Red on a page that does not exist yet is the normal result and says nothing.
/// At integration verify the results are compared with the final ones (Core/StillWorks.fs): a test that passed at both ends is "still works",
/// and a criterion whose every passing test is one of those is named. Visible specs only: holdouts are never run or listed here.
/// The result is stored in acceptance-baseline.json (a resume does not run it again) and ledgered with its duration.
public static class AcceptanceBaseline
{
    private static readonly TimeSpan Cap = TimeSpan.FromMinutes(10);
    private static readonly ConcurrentDictionary<string, (Task Task, CancellationTokenSource Cancel)> Running = new();

    public sealed record StoredTest(string File, string Title, string Status);
    public sealed record Stored(bool Known, string? Reason, long Ms, List<StoredTest> Tests);

    public static string PathOf(FactorySettings s, string runId) => Path.Combine(s.Workspace.RunDir(runId), "acceptance-baseline.json");

    /// Starts the baseline run in the background, once per run. Returns at once; `CompleteAsync` waits for it.
    public static void Start(FactoryServices svc, string runId, Handover handover, CancellationToken ct)
    {
        if (handover.AcceptanceSpecs.IsEmpty || File.Exists(PathOf(svc.Settings, runId))) return;
        var cancel = CancellationTokenSource.CreateLinkedTokenSource(ct); // the run's own token, plus `AbandonAsync` for a run that ends before dispatch
        Running[runId] = (Task.Run(() => RunAsync(svc, runId, handover, cancel.Token), CancellationToken.None), cancel);
    }

    /// Waits for a baseline run this process started. Nothing to wait for on a resume or when it did not start; never throws.
    public static async Task CompleteAsync(string runId)
    {
        if (Running.TryRemove(runId, out var running))
        {
            await running.Task;
            running.Cancel.Dispose();
        }
    }

    /// For a run that ends without reaching dispatch (plan rejected, an error, a cancellation): stops the baseline run, so its sandbox and checkout are
    /// gone and nothing is left to fault unobserved, and waits for it. Nothing to do when `CompleteAsync` already took it. Never throws.
    public static async Task AbandonAsync(string runId)
    {
        if (!Running.TryRemove(runId, out var running)) return;
        try
        {
            await running.Cancel.CancelAsync();
            await running.Task;
        }
        catch (Exception) { /* observed; a baseline that cannot stop cleanly must not hide how the run ended */ }
        finally { running.Cancel.Dispose(); }
    }

    public static async Task RunAsync(FactoryServices svc, string runId, Handover handover, CancellationToken ct)
    {
        var clock = Stopwatch.StartNew();
        Stored result;
        try
        {
            var git = svc.RepoGits.Count > 0 && svc.RepoGits.GetValueOrDefault("Ui") is { } ui ? ui : svc.Git;
            await using var checkout = await git.BaselineCheckoutAsync(runId, ct, svc.Settings.Workspace.BaseBranch);
            var paths = handover.AcceptanceSpecs.Select(a => a.Path).ToList();
            foreach (var path in paths) Seed(HandoverInput.RunSpecsFolder(svc.Settings.Workspace.RunDir(runId)), checkout.Path, path);
            var tests = new List<PlaywrightReport.TestResult>();
            using var cap = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cap.CancelAfter(Cap);
            // ledgerRow: false: a red base is the normal case and must not read as a failed check
            await svc.Verify.AcceptanceAsync(runId, svc.Settings.Verify.AcceptanceCommand, checkout.Path, paths, cap.Token,
                stage: "acceptance_baseline", logTail: false, tests: tests, ledgerRow: false);
            result = tests.Count > 0
                ? new Stored(true, null, clock.ElapsedMilliseconds, [.. tests.Select(t => new StoredTest(t.File, t.Title, t.Status))])
                : new Stored(false, "the run left no readable report", clock.ElapsedMilliseconds, []);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; } // the run itself was stopped: record nothing
        catch (OperationCanceledException) { result = new Stored(false, $"it timed out after {Cap.TotalMinutes:0} minutes", clock.ElapsedMilliseconds, []); }
        catch (Exception e) { result = new Stored(false, "it could not run: " + Short(e.Message), clock.ElapsedMilliseconds, []); }

        try
        {
            await File.WriteAllTextAsync(PathOf(svc.Settings, runId), JsonSerializer.Serialize(result), CancellationToken.None);
            await svc.LogAsync(runId, "acceptance_baseline", LedgerKinds.AcceptanceBaseline, outcome: result.Known ? "recorded" : "unknown",
                payload: JsonSerializer.Serialize(new { ms = result.Ms, reason = result.Reason, tests = result.Tests.Select(t => new { file = t.File, title = t.Title, status = t.Status }) }), ct: CancellationToken.None);
        }
        catch (Exception) { /* a baseline that cannot be recorded is the same as one that did not run */ }
    }

    /// At integration verify: compares the stored baseline with this run's tests and ledgers the lines a person reads. Never throws.
    public static async Task CompareAsync(FactoryServices svc, string runId, Handover handover, IReadOnlyList<PlaywrightReport.TestResult> final, CancellationToken ct)
    {
        try
        {
            FSharpOption<FSharpList<AcceptanceTestResult>> before = FSharpOption<FSharpList<AcceptanceTestResult>>.None;
            var reason = "it did not run";
            if (File.Exists(PathOf(svc.Settings, runId)) && JsonSerializer.Deserialize<Stored>(await File.ReadAllTextAsync(PathOf(svc.Settings, runId), ct)) is { } stored)
            {
                reason = stored.Reason ?? reason;
                if (stored.Known) before = FSharpOption<FSharpList<AcceptanceTestResult>>.Some(Results(stored.Tests));
            }
            var report = Core.StillWorks(handover, before, reason, Results(final.Select(t => new StoredTest(t.File, t.Title, t.Status))));
            await svc.LogAsync(runId, "acceptance_baseline", LedgerKinds.AcceptanceBaseline, outcome: report.Known ? "compared" : "unknown",
                payload: JsonSerializer.Serialize(new { lines = report.Lines, warned = report.Warned, still_works = report.Labelled.Length }), ct: ct);
        }
        catch (Exception) when (!ct.IsCancellationRequested) { /* never blocks */ }
    }

    /// The PR text for the last comparison, or "".
    public static async Task<string> SectionAsync(FactoryServices svc, string runId, CancellationToken ct)
    {
        var rows = new List<LedgerEvent>();
        await foreach (var e in svc.Ledger.ReadAsync(runId, ct))
            if (e.Kind == LedgerKinds.AcceptanceBaseline) rows.Add(e);
        return StillWorksRows.Section(rows) is { } section ? "\n" + section : "";
    }

    private static FSharpList<AcceptanceTestResult> Results(IEnumerable<StoredTest> tests) =>
        ListModule.OfSeq(tests.Select(t => new AcceptanceTestResult(t.File, t.Title, t.Status)));

    private static string Short(string message) => (message.Split('\n')[0].Trim() is { Length: > 160 } s ? s[..160] : message.Split('\n')[0].Trim());

    /// Copies one frozen file into the checkout, only when the base has none at that path; paths stay inside both roots.
    private static void Seed(string source, string checkout, string rel)
    {
        if (!Directory.Exists(source) || Path.IsPathRooted(rel) || rel.Split('/').Contains("..")) return;
        var from = Path.GetFullPath(Path.Combine(source, rel));
        var to = Path.GetFullPath(Path.Combine(checkout, rel));
        if (!from.StartsWith(Path.GetFullPath(source) + Path.DirectorySeparatorChar) || !to.StartsWith(Path.GetFullPath(checkout) + Path.DirectorySeparatorChar)) return;
        if (!File.Exists(from) || File.Exists(to)) return;
        Directory.CreateDirectory(Path.GetDirectoryName(to)!);
        File.Copy(from, to);
    }
}
