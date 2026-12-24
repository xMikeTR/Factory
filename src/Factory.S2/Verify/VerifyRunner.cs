using Microsoft.FSharp.Core;
using System.Text.Json;
using Factory.Core;
using Factory.Harness;
using Factory.Harness.Sandbox;
using Factory.Harness.Telemetry;
using Factory.S2.Git;

namespace Factory.S2.Verify;

using Core = Factory.Core.Core;

/// Runs verify entries exactly as the plan declared them. The agent never runs these on its own
/// behalf and cannot edit them: the plan is frozen, and verify scripts sit under protected paths.
public sealed partial class VerifyRunner(ILedger ledger, ISandboxFactory sandboxes, GitWorkspace git, TimeSpan? suiteTimeout = null)
{
    /// Automated entries run in order, each against the tree as it found it: whatever a check
    /// writes (generated code, logs) is reverted before the next one starts, so one check cannot
    /// break another. Cleanup always runs, pass or fail, and a failing cleanup counts as a failed
    /// outcome: leftover seeded state would make the next run lie.
    /// Manual entries are logged as pending; they gate the merge tier, not the task.
    /// A refused restore (RestoreGate) runs nothing: the single outcome carries the gate's reasons.
    /// `stage` labels the ledger row: "verify" (green run), "red_run" or "stash_check".
    public async Task<List<VerifyOutcome>> RunTaskAsync(
        string runId, string teamId, PlannedTask task, int attempt, string worktree, CancellationToken ct, string stage = "verify",
        string? conventionCommand = null)
    {
        var taskId = task.Id.Value;
        var env = new Dictionary<string, string>
        {
            ["FACTORY_RUN_ID"] = runId,
            ["FACTORY_TASK_ID"] = taskId,
            ["FACTORY_VERIFY_NS"] = stage == "verify" ? $"{runId}-{taskId}-{attempt}" : $"{runId}-{taskId}-{attempt}-{stage}",
        };
        await using var sandbox = await sandboxes.ForTeamAsync(teamId, worktree, ct);
        var outcomes = new List<VerifyOutcome>();
        var bailed = new List<string>(); // checks run with stop-at-first-failure (red_run, stash_check)
        if (sandbox.RestoreRefusal is { } refusal) outcomes.Add(RestoreRefusal.outcome(Core.ToList(refusal)));

        foreach (var entry in sandbox.RestoreRefusal is null ? task.Verify : Enumerable.Empty<VerifyEntry>())
        {
            switch (entry)
            {
                case VerifyEntry.Automated { Item: var a }:
                    await using (await git.LeaveAsFoundAsync(worktree, ct))
                    try
                    {
                        outcomes.Add(ToOutcome(a.Name, await FactoryTelemetry.CheckAsync("test", a.Name, () => sandbox.RunAsync(FailFastCommand(stage, a.Name, a.Run, bailed), worktree, TimeSpan.FromSeconds(a.TimeoutSeconds), env, ct))));
                    }
                    finally
                    {
                        if (a.Cleanup?.Value is { } cleanup)
                        {
                            var c = await sandbox.RunAsync(cleanup, worktree, TimeSpan.FromSeconds(a.TimeoutSeconds), env, CancellationToken.None);
                            if (!c.Succeeded) outcomes.Add(ToOutcome($"cleanup: {a.Name}", c));
                        }
                    }
                    break;
                case VerifyEntry.Manual { Item: var m } when stage == "verify":
                    await ledger.AppendAsync(new LedgerEvent(runId, "S2", "verify", LedgerKinds.Verify, TaskId: taskId, TeamId: teamId,
                        Outcome: "manual_pending", Payload: JsonSerializer.Serialize(new { attempt, name = m.Name, m.Instructions })), ct);
                    break;
                case VerifyEntry.Manual:
                    break;
            }
        }

        // The repo's own verify script: one more verdict, run against the tree as found like the rest.
        if (conventionCommand is not null && stage == "verify" && sandbox.RestoreRefusal is null)
            await using (await git.LeaveAsFoundAsync(worktree, ct))
                outcomes.Add(ToOutcome("verify", await FactoryTelemetry.CheckAsync("check", "verify", () => sandbox.RunAsync(conventionCommand, worktree, TimeSpan.FromMinutes(10), env, ct))));

        var passed = outcomes.Count > 0 && outcomes.All(o => o.ExitCode == 0);
        await ledger.AppendAsync(new LedgerEvent(runId, "S2", stage, LedgerKinds.Verify, TaskId: taskId, TeamId: teamId,
            Outcome: passed ? "passed" : "failed",
            Payload: JsonSerializer.Serialize(new
            {
                attempt,
                sandbox = sandbox.Kind,
                bailed = bailed.Count == 0 ? null : bailed,
                // A failing check keeps the end of its output (so `explain` can show why without the run folder); a passing one keeps none.
                outcomes = outcomes.Select(o => new { o.Name, o.ExitCode, o.DurationMs, Tail = o.ExitCode == 0 || o.OutputTail.Length == 0 ? null : TailOf(o.OutputTail) }),
            })), ct);
        return outcomes;
    }

    private const int TailChars = 2000;
    private static string TailOf(string output) => output.Length <= TailChars ? output : output[^TailChars..];

    /// Commands that are not tied to one task: decision checks from the registry, the full
    /// test suite on the integration branch, PObserve over the resulting logs.
    /// `decision` is set for a bound decision's check, so the row projects to designc's checks.jsonl.
    /// `stage` labels the ledger row: "integration_verify", or "close" for the suite on the merged commit.
    /// `spec` (and the `logs` it read) is set for one PObserve spec, so the row projects to designc as that spec's `pobserve/<Spec>` check.
    public async Task<VerifyOutcome> RunCommandAsync(string runId, string name, string command, string workDir, TimeSpan timeout, CancellationToken ct,
        string? decision = null, string stage = "integration_verify", string? spec = null, string? logs = null, bool suite = false)
    {
        await using var sandbox = await sandboxes.ForTeamAsync("integration", workDir, ct);
        // A decision check names the registry's own venv, which in the container is not the one it was built for.
        var run = decision is not null && sandbox.Kind == "docker" ? HostVenv.InContainer(command) : command;
        var env = new Dictionary<string, string> { ["FACTORY_RUN_ID"] = runId };
        if (suite) env["FACTORY_TEST_RESULTS"] = ResultsPath;
        var resultsFile = Path.Combine(workDir, ResultsPath);
        ProcessResult r;
        try
        {
            r = await FactoryTelemetry.CheckAsync(suite ? "test" : "check", name, () => sandbox.RunAsync(run, workDir, timeout, env, ct));
            if (suite && !r.Succeeded && !r.TimedOut)
            {
                // A failing test suite: sort the failures into flaky and real by re-running them alone.
                var results = Path.Combine(workDir, ResultsPath);
                var tests = File.Exists(results) ? JUnit.Parse(await File.ReadAllTextAsync(results, ct)) : null;
                r = (await ClassifyAsync(runId, "integration", sandbox, run, workDir, timeout, env, r, tests, ct)).Run;
            }
        }
        finally { if (suite && File.Exists(resultsFile)) File.Delete(resultsFile); }
        var outcome = ToOutcome(name, r);
        // Only a PObserve row carries spec and logs: every other row keeps its payload as it was.
        var tail = r.Tail(2000);
        var declared = run == command ? null : command;
        var payload = spec is null
            ? JsonSerializer.Serialize(new { name, command = run, declared, ExitCode = outcome.ExitCode, ms = outcome.DurationMs, sandbox = sandbox.Kind, tail })
            : JsonSerializer.Serialize(new { name, command = run, declared, ExitCode = outcome.ExitCode, ms = outcome.DurationMs, sandbox = sandbox.Kind, tail, spec, logs });
        await ledger.AppendAsync(new LedgerEvent(runId, "S2", stage, LedgerKinds.Verify, Decision: decision,
            Outcome: r.Succeeded ? "passed" : "failed", Payload: payload), ct);
        return outcome;
    }

    /// Where the acceptance command writes Playwright's JSON report, relative to the worktree.
    public const string AcceptanceReportPath = ".factory-results/acceptance.json";

    /// Runs the frozen specs once. The outcome is the command's; the failures are the spec files the
    /// report says failed, each resolved to a frozen path. A non-zero exit with no readable report is
    /// itself a failure (the specs could not run), never a pass.
    public async Task<(VerifyOutcome Outcome, IReadOnlyList<Factory.Harness.Verify.PlaywrightReport.Failure> Failures, IReadOnlyList<string> OnlySkipped)> AcceptanceAsync(
        string runId, string command, string worktree, IReadOnlyCollection<string> frozenPaths, CancellationToken ct, string stage = "integration_verify", bool logTail = true,
        List<Factory.Harness.Verify.PlaywrightReport.TestResult>? tests = null, bool ledgerRow = true)
    {
        var report = Path.Combine(worktree, AcceptanceReportPath);
        var dir = Path.GetDirectoryName(report)!;
        if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        try
        {
            await using var sandbox = await sandboxes.ForTeamAsync("integration", worktree, ct);
            var r = await FactoryTelemetry.CheckAsync("check", "acceptance", () => sandbox.RunAsync(command, worktree, SuiteTimeout, new Dictionary<string, string>
            {
                ["FACTORY_RUN_ID"] = runId,
                ["PLAYWRIGHT_JSON_OUTPUT_NAME"] = AcceptanceReportPath,
            }, ct));
            var failures = new List<Factory.Harness.Verify.PlaywrightReport.Failure>();
            var unreadable = false;
            var perFile = new List<Factory.Harness.Verify.PlaywrightReport.FileCounts>();
            if (File.Exists(report))
            {
                try
                {
                    var json = await File.ReadAllTextAsync(report, ct);
                    failures.AddRange(Factory.Harness.Verify.PlaywrightReport.Failures(json, frozenPaths));
                    perFile.AddRange(Factory.Harness.Verify.PlaywrightReport.Counts(json, frozenPaths));
                    tests?.AddRange(Factory.Harness.Verify.PlaywrightReport.Tests(json, frozenPaths));
                }
                catch (JsonException) { unreadable = true; }
            }
            // A skipped test (test.fixme) is not a pass: Playwright exits 0 when everything was skipped, so count by test.
            var total = perFile.Aggregate(new TestCounts(0, 0, 0), (a, f) => new TestCounts(a.Passed + f.Counts.Passed, a.Failed + f.Counts.Failed, a.Skipped + f.Counts.Skipped));
            var onlySkipped = perFile.Where(f => Core.ProvedNothing(f.Counts)).Select(f => f.File).ToList();
            var outcome = ToOutcome("acceptance", r);
            // a report that exists but cannot be read says nothing, so a zero exit does not stand as a pass
            if (outcome.ExitCode == 0 && (failures.Count > 0 || unreadable)) outcome = new VerifyOutcome(outcome.Name, 1, outcome.DurationMs, outcome.OutputTail);
            if (ledgerRow) await ledger.AppendAsync(new LedgerEvent(runId, "S2", stage, LedgerKinds.Verify,
                Outcome: Core.AcceptanceOutcome(outcome.ExitCode, perFile.Count > 0 && !unreadable ? FSharpOption<TestCounts>.Some(total) : FSharpOption<TestCounts>.None),
                Payload: JsonSerializer.Serialize(new { name = "acceptance", command, ExitCode = outcome.ExitCode, ms = outcome.DurationMs,
                    passed = total.Passed, skipped = total.Skipped,
                    failing = failures.Select(f => f.File), tail = logTail ? r.Tail(2000) : null,
                    tests = tests?.Select(t => new { file = t.File, title = t.Title, status = t.Status }) })), ct);
            return (outcome, failures, onlySkipped);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    /// Where the token lint command writes stylelint's JSON report, relative to the worktree.
    public const string TokenLintReportPath = ".factory-results/token-lint.json";

    private const string ScreenshotDir = ".factory-results/ux";

    /// Runs the repo's screenshot command once; it writes `<element-slug>__<state>__<breakpoint>.png` files into
    /// $FACTORY_SCREENSHOT_DIR (relative to the worktree). Returns the outcome and the shots it left, copied to `keepDir`.
    public async Task<(VerifyOutcome Outcome, IReadOnlyList<Factory.Core.UxShot> Shots)> ScreenshotsAsync(
        string runId, string command, string worktree, string keepDir, CancellationToken ct)
    {
        var dir = Path.Combine(worktree, ScreenshotDir);
        if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        Directory.CreateDirectory(dir);
        try
        {
            await using var sandbox = await sandboxes.ForTeamAsync("ux-review", worktree, ct);
            var r = await FactoryTelemetry.CheckAsync("check", "ux screenshots", () => sandbox.RunAsync(command, worktree, TimeSpan.FromMinutes(15), new Dictionary<string, string>
            {
                ["FACTORY_RUN_ID"] = runId,
                ["FACTORY_SCREENSHOT_DIR"] = ScreenshotDir,
            }, ct));
            Directory.CreateDirectory(keepDir);
            var shots = new List<Factory.Core.UxShot>();
            foreach (var file in Directory.EnumerateFiles(dir, "*.png", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
            {
                var kept = Path.Combine(keepDir, Path.GetFileName(file));
                File.Copy(file, kept, overwrite: true);
                if (Factory.Core.UxReview.parseShot(kept) is { } some) shots.Add(some.Value);
            }
            return (ToOutcome("ux screenshots", r), shots);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    /// Runs the token lint once (deterministic, no browser). The report path is passed as $FACTORY_LINT_REPORT
    /// so the command can aim `--output-file` at it. A non-zero exit with no readable report is a failure.
    public async Task<(VerifyOutcome Outcome, IReadOnlyList<Factory.Core.LintViolation> Violations)> TokenLintAsync(
        string runId, string command, string worktree, CancellationToken ct, string stage = "integration_verify")
    {
        var report = Path.Combine(worktree, TokenLintReportPath);
        var dir = Path.GetDirectoryName(report)!;
        if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        try
        {
            await using var sandbox = await sandboxes.ForTeamAsync("integration", worktree, ct);
            var r = await FactoryTelemetry.CheckAsync("check", "token lint", () => sandbox.RunAsync(command, worktree, TimeSpan.FromMinutes(10), new Dictionary<string, string>
            {
                ["FACTORY_RUN_ID"] = runId,
                ["FACTORY_LINT_REPORT"] = TokenLintReportPath,
            }, ct));
            var violations = new List<Factory.Core.LintViolation>();
            var unreadable = false;
            if (File.Exists(report))
            {
                try { violations.AddRange(Factory.Harness.Verify.StylelintReport.Violations(await File.ReadAllTextAsync(report, ct), sandbox.ToSandbox(worktree))); }
                catch (JsonException) { unreadable = true; }
            }
            var outcome = ToOutcome("token lint", r);
            if (outcome.ExitCode == 0 && (violations.Count > 0 || unreadable)) outcome = new VerifyOutcome(outcome.Name, 1, outcome.DurationMs, outcome.OutputTail);
            await ledger.AppendAsync(new LedgerEvent(runId, "S2", stage, LedgerKinds.Verify,
                Outcome: outcome.ExitCode == 0 ? "passed" : "failed",
                Payload: JsonSerializer.Serialize(new { name = "token lint", command, ExitCode = outcome.ExitCode, ms = outcome.DurationMs,
                    violations = violations.Count, tail = r.Tail(2000) })), ct);
            return (outcome, violations);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    /// Where a suite command writes JUnit XML, relative to its working directory. Passed to it as
    /// FACTORY_TEST_RESULTS; removed after reading so it never shows up as a change.
    public const string ResultsPath = ".factory-results/junit.xml";

    private static readonly TimeSpan DefaultSuiteTimeout = TimeSpan.FromMinutes(30);
    private TimeSpan SuiteTimeout => suiteTimeout ?? DefaultSuiteTimeout;

    /// The P2P baseline for a team: the suite's results on the team branch before its first task.
    /// Recorded once in the ledger and reused on resume. Null when the suite writes no JUnit XML,
    /// which turns the regression check off, or when it timed out (ledgered as timed_out, measured again on resume).
    public async Task<IReadOnlyList<TestResult>?> BaselineAsync(string runId, string teamId, string command, string worktree, CancellationToken ct)
    {
        await foreach (var e in ledger.ReadAsync(runId, ct))
            if (e is { Kind: LedgerKinds.Verify, Stage: "baseline" } && e.TeamId == teamId && e.Payload is not null && e.Outcome != "timed_out")
                return DecodeTests(e.Payload);

        var (tests, run) = await SuiteAsync(runId, teamId, command, worktree, ct);
        await ledger.AppendAsync(new LedgerEvent(runId, "S2", "baseline", LedgerKinds.Verify, TeamId: teamId,
            Outcome: run.TimedOut ? "timed_out" : tests is null ? "no_results" : "recorded",
            Payload: JsonSerializer.Serialize(new { tests = tests?.Select(t => new { name = t.Name, passed = t.Passed }) })), ct);
        return tests;
    }

    /// Run the suite after a green run and compare with the baseline. Null when nothing that
    /// passed before fails now; otherwise a failing outcome naming the regressions, which joins
    /// the green outcomes (so Passed is refused) and the next brief.
    public async Task<VerifyOutcome?> RegressionAsync(
        string runId, string teamId, PlannedTask task, IReadOnlyList<TestResult> baseline, string command, string worktree, CancellationToken ct)
    {
        var (current, r) = await SuiteAsync(runId, teamId, command, worktree, ct);
        if (r.TimedOut)
        {
            await ledger.AppendAsync(new LedgerEvent(runId, "S2", "regression", LedgerKinds.Verify, TaskId: task.Id.Value, TeamId: teamId,
                Outcome: "timed_out", Payload: JsonSerializer.Serialize(new { results = false })), ct);
            return ToOutcome("regression suite", r); // exit 124: no verdict either way
        }
        var names = Regression.regressions(Core.ToList(baseline), Core.ToList(current ?? [])).ToList();
        await ledger.AppendAsync(new LedgerEvent(runId, "S2", "regression", LedgerKinds.Verify, TaskId: task.Id.Value, TeamId: teamId,
            Outcome: names.Count == 0 ? "passed" : "failed",
            Payload: JsonSerializer.Serialize(new { regressions = names, results = current is not null })), ct);
        if (names.Count == 0) return null;
        var tail = "These tests passed before this task and fail now:\n" + string.Join("\n", names.Select(n => $"- {n}"))
            + (current is null ? "\n\nThe suite wrote no results (did it build?):\n" + r.Tail() : "");
        return new VerifyOutcome("regressions", 1, (long)r.Duration.TotalMilliseconds, tail);
    }

    private async Task<(List<TestResult>? Tests, ProcessResult Run)> SuiteAsync(string runId, string teamId, string command, string worktree, CancellationToken ct)
    {
        var results = Path.Combine(worktree, ResultsPath);
        var dir = Path.GetDirectoryName(results)!;
        if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        try
        {
            await using var sandbox = await sandboxes.ForTeamAsync(teamId, worktree, ct);
            var env = new Dictionary<string, string> { ["FACTORY_RUN_ID"] = runId, ["FACTORY_TEST_RESULTS"] = ResultsPath };
            var r = await FactoryTelemetry.CheckAsync("test", "test suite", () => sandbox.RunAsync(command, worktree, SuiteTimeout, env, ct));
            var tests = File.Exists(results) ? JUnit.Parse(await File.ReadAllTextAsync(results, ct)) : null;
            return await ClassifyAsync(runId, teamId, sandbox, command, worktree, SuiteTimeout, env, r, tests, ct);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    private static List<TestResult>? DecodeTests(string payload)
    {
        using var doc = JsonDocument.Parse(payload);
        if (!doc.RootElement.TryGetProperty("tests", out var tests) || tests.ValueKind != JsonValueKind.Array) return null;
        return tests.EnumerateArray()
            .Select(t => new TestResult(t.GetProperty("name").GetString()!, t.GetProperty("passed").GetBoolean()))
            .ToList();
    }

    private static VerifyOutcome ToOutcome(string name, ProcessResult r) =>
        new(name, r.TimedOut ? 124 : r.ExitCode, (long)r.Duration.TotalMilliseconds, MissingBrowser.keep(r.Output, r.Tail()));
}
