using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Factory.Core;
using Factory.Harness;
using Factory.S2.Git;
using Microsoft.FSharp.Collections;

namespace Factory.S2.Verify;

public sealed partial class VerifyRunner
{
    /// FACTORY_P2P_AFFECTED=off turns the affected-only part of the per-task P2P check off (default on).
    public bool P2pAffected { get; set; } = !string.Equals(Environment.GetEnvironmentVariable("FACTORY_P2P_AFFECTED"), "off", StringComparison.OrdinalIgnoreCase);

    private static FSharpList<T> FList<T>(IEnumerable<T> items) => ListModule.OfSeq(items);

    private static string Sha(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    /// The per-task pass-to-pass check on the tests the handover names for the task (`named.PassToPass`) plus the tests its change affects
    /// (dotnet-affected for C#, `vitest related` for TS). Exit codes only, no JUnit, so it works where the full-suite regression check is off.
    /// A command that already fails on the integration branch (baseline) is logged `baseline_red` and never blocks. Returns a failing outcome
    /// when a command that was green on the baseline fails now, which joins the green outcomes so the task is not green; null otherwise.
    /// Rows (kind verify): stage `p2p_baseline` {command, sha, exit}, once per command, reused; stage `p2p`, outcome
    /// passed | failed | baseline_red | timed_out | none, payload {command, tests, affected, exit, baseline_exit, attempt, baseline_red,
    /// already_red, per_test_unavailable}. A command red on the baseline is judged per test when its runner prints them (vitest): a test red
    /// on the baseline is ignored and listed in `already_red`, one that is red now and was not is a regression; where per-test results cannot
    /// be read the command is `baseline_red` as before, with the reason in `per_test_unavailable`. `skipTests` are `vitest related --exclude` globs.
    public async Task<VerifyOutcome?> P2pAsync(
        string runId, string teamId, PlannedTask task, int attempt, TaskTests? named, GitWorkspace workspace, string worktree, CancellationToken ct,
        IReadOnlyList<string>? skipTests = null)
    {
        var tests = (named is null ? [] : named.PassToPass.ToList()).Where(t => t.Command?.Value is not null).ToList();
        var commands = tests.Select(t => t.Command!.Value).Distinct().ToList();
        (AffectedTests? affected, string? reason, List<string> extra) = await AffectedAsync(runId, teamId, workspace, worktree, tests.Select(t => t.Path).ToHashSet(), skipTests ?? [], ct);
        foreach (var c in extra) if (!commands.Contains(c)) commands.Add(c);
        var paths = tests.Select(t => t.Path).Concat(affected?.Dotnet ?? []).Concat(affected?.Vitest ?? []).ToList();

        async Task Row(string outcome, string? command, int? exit, int? baselineExit, object? redCommands = null, object? alreadyRed = null, object? unavailable = null, object? newRed = null, object? unproven = null) =>
            await ledger.AppendAsync(new LedgerEvent(runId, "S2", "p2p", LedgerKinds.Verify, TaskId: task.Id.Value, TeamId: teamId, Outcome: outcome,
                Payload: JsonSerializer.Serialize(new
                {
                    command, tests = paths, affected = affected is null ? null : new { dotnet = affected.Dotnet, vitest = affected.Vitest },
                    reason, exit, baseline_exit = baselineExit, attempt, baseline_red = redCommands, already_red = alreadyRed, new_red = newRed, unproven, per_test_unavailable = unavailable, left_to_page_check = skipTests is { Count: > 0 } ? skipTests : null
                })), ct);

        if (commands.Count == 0) { await Row("none", null, null, null); return null; }

        var baselines = await BaselinesAsync(runId, teamId, commands, workspace, ct);
        var green = commands.Where(c => baselines[c].Exit == 0).ToList();
        var red = commands.Where(c => baselines[c].Exit != 0).ToList();
        var perTest = red.Where(c => baselines[c].Reading is not null).ToList();
        var unavailable = red.Where(c => baselines[c].Reading is null).ToDictionary(c => c, c => baselines[c].Note);
        if (green.Count == 0 && perTest.Count == 0)
        {
            await Row("baseline_red", TestPlan.shellLine(FList(commands)), null, baselines[commands[0]].Exit, red, null, unavailable.Count == 0 ? null : unavailable);
            return null;
        }

        var line = green.Count == 0 ? "" : TestPlan.shellLine(FList(green));
        await using var sandbox = await sandboxes.ForTeamAsync(teamId, worktree, ct);
        ProcessResult? r = null;
        if (green.Count > 0)
            r = await Factory.Harness.Telemetry.FactoryTelemetry.CheckAsync("test", "p2p", () => sandbox.RunAsync(line, worktree, SuiteTimeout, new Dictionary<string, string> { ["FACTORY_RUN_ID"] = runId }, ct));
        var results = new List<PerTest>();
        foreach (var c in perTest) results.Add(await RunPerTestAsync(sandbox, runId, c, worktree, baselines[c].Reading!, ct));
        var already = results.SelectMany(x => x.AlreadyRed).ToList();
        var newRed = results.SelectMany(x => x.NewRed).ToList();
        var unproven = results.Where(x => x.Unproven is not null).Select(x => x.Unproven!).ToList();
        object? Listed(List<string> keys) => keys.Count == 0 ? null : new { count = keys.Count, tests = Capped(keys) };
        var shown = string.Join("\n", new[] { line }.Concat(perTest).Where(x => x.Length > 0));

        var timedOut = (r?.TimedOut ?? false) ? r : null;
        var failedPerTest = results.Where(x => x.Outcome == "failed").ToList();
        var greenFailed = r is { TimedOut: false, ExitCode: not 0 };
        var outcome = P2pOutcome.decide(timedOut is not null, green.Count, greenFailed, ListModule.OfSeq(results.Select(x => x.Outcome)));
        var exit = outcome == "timed_out" ? 124 : greenFailed ? r!.ExitCode : failedPerTest.FirstOrDefault()?.Exit ?? 0;
        await Row(outcome, shown, exit, 0, red.Count == 0 ? null : red, Listed(already), unavailable.Count == 0 ? null : unavailable, Listed(newRed), unproven.Count == 0 ? null : unproven);
        if (outcome is "passed" or "unproven") return null; // unproven is recorded as such and never blocks
        if (outcome == "timed_out") return ToOutcome("p2p", timedOut!);
        var text = new List<string>();
        if (greenFailed) text.Add(line + "\n" + r!.Tail(2000));
        text.AddRange(failedPerTest.Select(x => x.Text));
        return new VerifyOutcome("p2p", 1, (long)(r?.Duration ?? results[0].Run.Duration).TotalMilliseconds,
            "These tests passed before this task and fail now:\n" + string.Join("\n", text));
    }

    /// Exit code of each command on the integration branch, run once per command text (sha256) and read back from the ledger after that.
    /// A red vitest command also records which tests were red (`failed_tests`), or why that could not be read (`per_test`).
    private async Task<Dictionary<string, Baseline>> BaselinesAsync(string runId, string teamId, List<string> commands, GitWorkspace workspace, CancellationToken ct)
    {
        var known = new Dictionary<string, Baseline>();
        await foreach (var e in ledger.ReadAsync(runId, ct))
            if (e is { Kind: LedgerKinds.Verify, Stage: "p2p_baseline", Payload: not null })
            {
                using var doc = JsonDocument.Parse(e.Payload);
                var root = doc.RootElement;
                FSharpSet<string>? Strings(string name) => root.TryGetProperty(name, out var f) && f.ValueKind == JsonValueKind.Array ? SetModule.OfSeq(f.EnumerateArray().Select(x => x.GetString()!)) : null;
                // a row without what passed (written before this was recorded) cannot say what is new: judged by exit code, with the reason
                var reading = Strings("failed_tests") is { } failed && Strings("passed_digests") is { } digests && Strings("passed_files") is { } files
                    ? new P2pResults.BaselineReading(failed, digests, files) : null;
                var note = root.TryGetProperty("per_test", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString() : null;
                known[root.GetProperty("sha").GetString()!] = new Baseline(root.GetProperty("exit").GetInt32(), reading, reading is null ? note ?? "recorded without per-test results: judged by exit code" : null);
            }
        var missing = commands.Where(c => !known.ContainsKey(Sha(c))).ToList();
        if (missing.Count > 0)
        {
            await using var checkout = await workspace.BaselineCheckoutAsync(runId, ct);
            await using var sandbox = await sandboxes.ForTeamAsync($"{teamId}-p2p-baseline", checkout.Path, ct);
            foreach (var c in missing)
            {
                var r = await Factory.Harness.Telemetry.FactoryTelemetry.CheckAsync("test", "p2p baseline", () => sandbox.RunAsync(BaselineCommand(c), checkout.Path, SuiteTimeout, new Dictionary<string, string> { ["FACTORY_RUN_ID"] = runId }, ct));
                var exit = r.TimedOut ? 124 : r.ExitCode;
                var (reading, note) = ReadBaseline(c, checkout.Path, exit, r);
                known[Sha(c)] = new Baseline(exit, reading, note);
                await ledger.AppendAsync(new LedgerEvent(runId, "S2", "p2p_baseline", LedgerKinds.Verify, TeamId: teamId,
                    Outcome: exit == 0 ? "recorded" : "baseline_red",
                    Payload: JsonSerializer.Serialize(new { command = c, sha = Sha(c), exit, failed_tests = reading?.Failed.OrderBy(x => x, StringComparer.Ordinal).ToList(), passed_digests = reading?.PassedDigests.OrderBy(x => x, StringComparer.Ordinal).ToList(), passed_files = reading?.PassedFiles.OrderBy(x => x, StringComparer.Ordinal).ToList(), per_test = note })), ct);
            }
        }
        return commands.ToDictionary(c => c, c => known[Sha(c)]);
    }

    private sealed record AffectedTests(List<string> Dotnet, List<string> Vitest);

    /// The tests the task's change reaches: (affected, reason when it could not be had, extra commands to run). Never throws on a tool problem.
    private async Task<(AffectedTests? Affected, string? Reason, List<string> Commands)> AffectedAsync(
        string runId, string teamId, GitWorkspace workspace, string worktree, HashSet<string> alreadyNamed, IReadOnlyList<string> skipTests, CancellationToken ct)
    {
        if (!P2pAffected) return (null, "FACTORY_P2P_AFFECTED=off", []);
        var changed = (await workspace.TaskPathsAsync(worktree, runId, ct)).Select(p => p.Replace('\\', '/')).ToList();
        var files = (await workspace.RepoFilesAsync(worktree, ct)).Select(p => p.Replace('\\', '/')).ToList();
        var dotnet = new List<string>();
        var vitest = new List<string>();
        var commands = new List<string>();
        string? reason = null;

        var projects = files.Where(f => f.EndsWith(".csproj", StringComparison.Ordinal) || f.EndsWith(".fsproj", StringComparison.Ordinal)).ToList();
        var owning = Affected.owningProjects(FList(projects), FList(changed));
        if (!owning.IsEmpty)
        {
            await using var sandbox = await sandboxes.ForTeamAsync($"{teamId}-p2p-affected", worktree, ct);
            var r = await Factory.Harness.Telemetry.FactoryTelemetry.CheckAsync("test", "affected tests", () => sandbox.RunAsync(Affected.dotnetCommand(owning), worktree, TimeSpan.FromMinutes(5), new Dictionary<string, string>(), ct));
            var parsed = Affected.parseDotnet(r.TimedOut ? 124 : r.ExitCode, r.Output);
            if (parsed.IsError) reason = r.ExitCode == 127 ? "dotnet-affected is not installed" : parsed.ErrorValue;
            else
                foreach (var (path, command) in Affected.dotnetTests(FList((await ReadProjectsAsync(parsed.ResultValue, worktree, ct)).Select(t => Tuple.Create(t.Item1, t.Item2)))))
                    if (!alreadyNamed.Contains(path)) { dotnet.Add(path); commands.Add(command); }
        }

        var packages = new List<Tuple<string, string>>();
        foreach (var p in files.Where(f => f == "package.json" || f.EndsWith("/package.json", StringComparison.Ordinal)))
            packages.Add(Tuple.Create(p, await File.ReadAllTextAsync(Path.Combine(worktree, p), ct)));
        foreach (var (dir, relatedFiles, command) in Affected.vitestRelatedWith(FList(skipTests), FList(packages), FList(changed)))
        {
            vitest.AddRange(relatedFiles.Select(f => dir.Length == 0 ? f : $"{dir}/{f}"));
            commands.Add(command);
        }
        return (reason is null ? new AffectedTests(dotnet, vitest) : null, reason, commands);
    }

    /// (repo-relative path, text) of each affected project dotnet-affected printed.
    private static async Task<List<(string, string)>> ReadProjectsAsync(IEnumerable<string> absolute, string worktree, CancellationToken ct)
    {
        var result = new List<(string, string)>();
        foreach (var path in absolute)
        {
            if (Affected.relativeTo(worktree, path)?.Value is not { } relative || !File.Exists(Path.Combine(worktree, relative))) continue;
            result.Add((relative, await File.ReadAllTextAsync(Path.Combine(worktree, relative), ct)));
        }
        return result;
    }
}
