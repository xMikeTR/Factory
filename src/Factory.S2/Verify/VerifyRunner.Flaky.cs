using System.Text;
using System.Text.Json;
using Factory.Core;
using Factory.Harness;
using Factory.Harness.Sandbox;

namespace Factory.S2.Verify;

/// A failing test is not taken at its first word on a shared machine: the failing tests alone are run once more with the machine
/// to themselves. Passing then means flaky (recorded, not failed); failing again is a real failure.
public static class FlakeRerun
{
    public const string Stage = "flaky_test";
    private const int MaxTests = 25; // a long list of failures is a broken build, not flakes

    /// The command that runs only `failing` (JUnit names, "class.method"), for the stacks we know; null for any other command,
    /// which is then re-run whole.
    public static string? Filtered(string command, IReadOnlyList<string> failing)
    {
        var names = failing.Select(n => n.Split('(')[0]).Distinct().ToList();
        if (names.Count == 0 || names.Any(n => n.Any(c => !(char.IsLetterOrDigit(c) || c is '.' or '_' or '-' or ' ')))) return null;
        var method = names.Select(n => n[(n.LastIndexOf('.') + 1)..]).Distinct().ToList();
        if (command.Contains("dotnet test", StringComparison.Ordinal))
            return $"{command} --filter \"{string.Join("|", names.Select(n => $"FullyQualifiedName~{n}"))}\"";
        if (command.Contains("pytest", StringComparison.Ordinal)) return $"{command} -k \"{string.Join(" or ", method)}\"";
        if (command.Contains("vitest", StringComparison.Ordinal) || command.Contains("jest", StringComparison.Ordinal))
            return $"{command} -t \"{string.Join("|", method)}\"";
        return null;
    }

    /// The PR body's flaky-test list from `flaky_test` ledger rows; null when none.
    public static string? Section(IEnumerable<LedgerEvent> rows)
    {
        var lines = new List<string>();
        foreach (var e in rows.Where(e => e is { Stage: Stage, Payload: not null }))
            try
            {
                using var doc = JsonDocument.Parse(e.Payload!);
                foreach (var t in doc.RootElement.GetProperty("tests").EnumerateArray()) lines.Add($"- `{t.GetString()}`");
            }
            catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException) { /* not our row */ }
        if (lines.Count == 0) return null;
        return "### Flaky tests\nThese failed once and passed when re-run alone, so they did not fail the check:\n" + string.Join("\n", lines.Distinct()) + "\n";
    }
}

public sealed partial class VerifyRunner
{
    /// After a suite run that failed: re-run the failing tests alone once (inside the exclusive section) and sort them.
    /// Returns the tests as they stand after (flaky ones count as passed) and the run to judge: the first run unless every
    /// failure turned out flaky, then the clean re-run. Needs the JUnit results of `first` (`tests`); without them nothing is classified.
    private async Task<(List<TestResult>? Tests, ProcessResult Run)> ClassifyAsync(
        string runId, string? teamId, ICommandSandbox sandbox, string command, string worktree, TimeSpan timeout,
        IReadOnlyDictionary<string, string> env, ProcessResult first, List<TestResult>? tests, CancellationToken ct)
    {
        if (first.Succeeded || tests is null) return (tests, first);
        var failing = tests.Where(t => !t.Passed).Select(t => t.Name).ToList();
        if (failing.Count == 0 || failing.Count > 25) return (tests, first);

        var rerun = FlakeRerun.Filtered(command, failing) ?? command;
        var results = Path.Combine(worktree, ResultsPath);
        if (File.Exists(results)) File.Delete(results);
        var again = sandbox is IRunsAlone alone
            ? await alone.RunAloneAsync(rerun, worktree, timeout, env, ct)
            : await sandbox.RunAsync(rerun, worktree, timeout, env, ct);
        var second = File.Exists(results) ? JUnit.Parse(await File.ReadAllTextAsync(results, ct)) : [];
        // Flaky only when the re-run is clean overall and the test is seen passing in it: a test that did not run proves nothing.
        var passedNow = again.Succeeded ? second.Where(t => t.Passed).Select(t => t.Name).ToHashSet() : [];
        var flaky = failing.Where(passedNow.Contains).ToList();
        if (flaky.Count > 0)
            await ledger.AppendAsync(new LedgerEvent(runId, "S2", FlakeRerun.Stage, LedgerKinds.Verify, TeamId: teamId, Outcome: "flaky",
                Payload: JsonSerializer.Serialize(new { tests = flaky, command, rerun })), ct);
        var adjusted = tests.Select(t => flaky.Contains(t.Name) ? new TestResult(t.Name, true) : t).ToList();
        return (adjusted, flaky.Count == failing.Count ? again : first);
    }
}
