using System.Text.Json;
using Factory.Core;
using Factory.Harness;
using Factory.Harness.Sandbox;

namespace Factory.S2.Verify;

public sealed partial class VerifyRunner
{
    /// What a baseline run of one command says: its exit code, and for a red one which tests were red (null when that could not be read, with why).
    private sealed record Baseline(int Exit, HashSet<string>? Failed, string? Note);

    /// The command as the baseline runs it: wrapped to print vitest's per-test report when the runner is recognised.
    private static string BaselineCommand(string command) => P2pResults.wrap(command)?.Value ?? command;

    /// The per-test reading of a baseline run that was red. Null set means "judge this command by its exit code as before", with the reason.
    private static (HashSet<string>? Failed, string? Note) ReadBaseline(string command, string checkout, int exit, ProcessResult run)
    {
        if (exit == 0) return (null, null);
        if (P2pResults.wrap(command) is null) return (null, "runner not recognised: judged by exit code");
        if (exit == 124) return (null, "timed out: judged by exit code");
        var parsed = P2pResults.parse(P2pResults.rootOf(checkout, command), run.Output);
        if (parsed.IsError) return (null, parsed.ErrorValue + ": judged by exit code");
        if (parsed.ResultValue.Failed.IsEmpty) return (null, "red without a failed test: judged by exit code");
        return (parsed.ResultValue.Failed.ToHashSet(), null);
    }

    private sealed record PerTest(string Outcome, int Exit, List<string> Regressions, List<string> AlreadyRed, string Text, ProcessResult Run);

    /// A command red on the baseline, run again: a test red now and not red on the baseline is a regression; one already red is ignored.
    private async Task<PerTest> RunPerTestAsync(ICommandSandbox sandbox, string runId, string command, string worktree, HashSet<string> baselineRed, CancellationToken ct)
    {
        var r = await Factory.Harness.Telemetry.FactoryTelemetry.CheckAsync("test", "p2p", () => sandbox.RunAsync(P2pResults.wrap(command)!.Value, worktree, SuiteTimeout, new Dictionary<string, string> { ["FACTORY_RUN_ID"] = runId }, ct));
        if (r.TimedOut) return new PerTest("timed_out", 124, [], [], command, r);
        if (r.ExitCode == 0) return new PerTest("passed", 0, [], [], command, r);
        var parsed = P2pResults.parse(P2pResults.rootOf(worktree, command), r.Output);
        // Red now and no per-test report to say it is only the old red: stay strict, as before.
        if (parsed.IsError || parsed.ResultValue.Failed.IsEmpty)
            return new PerTest("failed", r.ExitCode, [], [], command + "\n(no per-test report: " + (parsed.IsError ? parsed.ErrorValue : "red without a failed test") + ")\n" + r.Tail(2000), r);
        var now = parsed.ResultValue;
        var regressions = P2pResults.regressions(baselineRed.ToFSharpSet(), now).ToList();
        var already = P2pResults.alreadyRed(baselineRed.ToFSharpSet(), now).ToList();
        if (regressions.Count == 0) return new PerTest("passed", r.ExitCode, [], already, command, r);
        var lines = regressions.Select(k => "- " + k + (now.Messages.TryGetValue(k, out var m) && m.Length > 0 ? ": " + m : ""));
        return new PerTest("failed", r.ExitCode, regressions, already, command + "\n" + string.Join("\n", lines), r);
    }
}

internal static class P2pSetExtensions
{
    public static Microsoft.FSharp.Collections.FSharpSet<string> ToFSharpSet(this IEnumerable<string> items) => Microsoft.FSharp.Collections.SetModule.OfSeq(items);
}
