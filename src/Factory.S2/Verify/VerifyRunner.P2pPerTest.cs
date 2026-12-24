using System.Text.Json;
using Factory.Core;
using Factory.Harness;
using Factory.Harness.Sandbox;

namespace Factory.S2.Verify;

public sealed partial class VerifyRunner
{
    /// What a baseline run of one command says: its exit code, and for a red one which tests were red (null when that could not be read, with why).
    private sealed record Baseline(int Exit, P2pResults.BaselineReading? Reading, string? Note);

    /// Most keys one ledger row lists; the row says how many there were.
    private const int ListCap = 50;
    private static List<string> Capped(IEnumerable<string> keys) => keys.Take(ListCap).ToList();

    /// The command as the baseline runs it: wrapped to print vitest's per-test report when the runner is recognised.
    private static string BaselineCommand(string command) => P2pResults.wrap(command)?.Value ?? command;

    /// The per-test reading of a baseline run that was red. Null set means "judge this command by its exit code as before", with the reason.
    private static (P2pResults.BaselineReading? Reading, string? Note) ReadBaseline(string command, string checkout, int exit, ProcessResult run)
    {
        if (exit == 0) return (null, null);
        if (P2pResults.wrap(command) is null) return (null, "runner not recognised: judged by exit code");
        if (exit == 124) return (null, "timed out: judged by exit code");
        var parsed = P2pResults.parse(P2pResults.rootOf(checkout, command), run.Output);
        if (parsed.IsError) return (null, parsed.ErrorValue + ": judged by exit code");
        if (parsed.ResultValue.Failed.IsEmpty) return (null, "red without a failed test: judged by exit code");
        return (P2pResults.baselineOf(parsed.ResultValue), null);
    }

    /// Outcome passed | failed | unproven. Unproven: red now and no per-test reading to say it is a regression (no report, a timeout, red without a
    /// failed test), where the command was red on the baseline too: nothing proves this task broke it, so it does not block, and the ledger says why.
    private sealed record PerTest(string Outcome, int Exit, List<string> Regressions, List<string> AlreadyRed, List<string> NewRed, string Text, ProcessResult Run, string? Unproven = null);

    /// A command red on the baseline, run again. Judged against what PASSED on the baseline: a test that passed there and is red now (or a suite that
    /// had a passed test there and does not load now) is a regression; a test red there is ignored; any other red (the suite did not load there, the
    /// test did not exist) is listed as new red and does not block.
    private async Task<PerTest> RunPerTestAsync(ICommandSandbox sandbox, string runId, string command, string worktree, P2pResults.BaselineReading baseline, CancellationToken ct)
    {
        var r = await Factory.Harness.Telemetry.FactoryTelemetry.CheckAsync("test", "p2p", () => sandbox.RunAsync(P2pResults.wrap(command)!.Value, worktree, SuiteTimeout, new Dictionary<string, string> { ["FACTORY_RUN_ID"] = runId }, ct));
        PerTest Unproven(string why, int exit) => new("unproven", exit, [], [], [], command, r, command + ": " + why);
        if (r.TimedOut) return Unproven("timed out, and the command was already red on the baseline", 124);
        if (r.ExitCode == 0) return new PerTest("passed", 0, [], [], [], command, r);
        var parsed = P2pResults.parse(P2pResults.rootOf(worktree, command), r.Output);
        if (parsed.IsError) return Unproven("red with no per-test report (" + parsed.ErrorValue + "), and the command was already red on the baseline", r.ExitCode);
        var now = parsed.ResultValue;
        if (now.Failed.IsEmpty) return Unproven("red without a failed test, and the command was already red on the baseline", r.ExitCode);
        var j = P2pResults.judge(baseline, now);
        string Line(string k) => "- " + k + (now.Messages.TryGetValue(k, out var m) && m.Length > 0 ? ": " + m : "");
        if (j.Regressions.IsEmpty) return new PerTest("passed", r.ExitCode, [], j.AlreadyRed.ToList(), j.NewRed.ToList(), command, r);
        return new PerTest("failed", r.ExitCode, j.Regressions.ToList(), j.AlreadyRed.ToList(), j.NewRed.ToList(), command + "\n" + string.Join("\n", j.Regressions.Select(Line)), r);
    }
}
