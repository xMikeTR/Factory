using System.Text.Json;
using Factory.Core;
using Factory.Harness;
using Factory.Harness.Registry;
using Microsoft.FSharp.Collections;

namespace Factory.S2.Verify;

public sealed partial class VerifyRunner
{
    /// The generated paths test of each page this task is the sole last writer of, run in the task's own green verify: until now it ran
    /// only at integration, and the p2p check leaves it out for a page the task writes. A failing outcome joins the green outcomes.
    /// Needs the runner image (like the page check), so it does nothing elsewhere. Row (kind verify) stage `ui_page_paths`.
    public async Task<VerifyOutcome?> PagePathsAsync(
        string runId, string teamId, Handover handover, PlannedTask task, FSharpList<PlannedTask> plan, int attempt, string worktree, CancellationToken ct)
    {
        var files = UiPageTests.SoleLastWriterPages(handover, task, plan)
            .Select(s => $"ui-contract/tests/{s.Screen}.paths.page.test.tsx").Where(f => File.Exists(Path.Combine(worktree, f))).ToList();
        if (files.Count == 0) return null;
        await using var sandbox = await sandboxes.ForTeamAsync(teamId, worktree, ct);
        if (sandbox.Kind != "docker" || sandbox.RestoreRefusal is not null) return null;
        var command = "npx vitest run --project ui-page --reporter=default " + string.Join(" ", files.Select(f => "'" + f + "'"));
        ProcessResult r;
        await using (await git.LeaveAsFoundAsync(worktree, ct))
            r = await Factory.Harness.Telemetry.FactoryTelemetry.CheckAsync("test", "ui page paths", () => sandbox.RunAsync(command, worktree, TimeSpan.FromMinutes(5),
                new Dictionary<string, string> { ["CHROME_PATH"] = UiPreviewRunner.ChromePath, ["CI"] = "1", ["FACTORY_RUN_ID"] = runId }, ct));
        await ledger.AppendAsync(new LedgerEvent(runId, "S2", "ui_page_paths", LedgerKinds.Verify, TaskId: task.Id.Value, TeamId: teamId,
            Outcome: r.TimedOut ? "timed_out" : r.ExitCode == 0 ? "passed" : "failed",
            Payload: JsonSerializer.Serialize(new { attempt, command, files, exit = r.TimedOut ? 124 : r.ExitCode, duration_ms = (long)r.Duration.TotalMilliseconds })), ct);
        return r.ExitCode == 0 && !r.TimedOut ? null : ToOutcome("ui page paths", r);
    }
}
