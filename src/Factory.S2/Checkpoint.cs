using System.Text.Json;
using Factory.Harness;

namespace Factory.S2;

/// A change run that cannot go on until the design is fixed parks here, never ships without the failed part. The run ends `checkpoint`
/// (a unit or the full check failed) or `checkpoint_drift` (registry main moved); both exit 3 and resume with the same --run-id once the
/// design on `change/<id>` is fixed, re-sent and the new head approved. Units already built stay on the code branch and are not rebuilt.
public static class Checkpoint
{
    public const string Status = "checkpoint";
    public const string DriftStatus = "checkpoint_drift";

    public static string NextStep(string runId, string change) =>
        $"fix the design on change/{change}, re-send, approve the new head on the PR, then re-run with --run-id {runId}";

    public static string UnitMessage(string runId, string change, string unit, string why) =>
        $"unit {unit} failed its gates ({UnitReport.OneLine(why)}). Earlier units stay on {Git.GitWorkspace.IntegrationBranch(runId)}. Next: {NextStep(runId, change)}";

    public static string FullCheckMessage(string runId, string change, string commit, string findings) =>
        $"the full check of the units built so far against the re-approved design {commit[..Math.Min(10, commit.Length)]} failed ({UnitReport.OneLine(findings)}). Next: {NextStep(runId, change)}";

    public static string DriftMessage(string runId, string change, IReadOnlyList<string> commits) =>
        $"registry main has moved since this design was approved; new on main: {string.Join("; ", commits.Take(5))}{(commits.Count > 5 ? $"; and {commits.Count - 5} more" : "")}. " +
        $"Next: bring main into change/{change} (designc), re-send, approve, then re-run with --run-id {runId}";

    /// The ledger row that says why the run parked (run ledger only).
    public static async Task LogAsync(FactoryServices svc, string runId, string kind, string change, string message, string? unit = null, IReadOnlyList<string>? commits = null, CancellationToken ct = default) =>
        await svc.LogAsync(runId, "checkpoint", LedgerKinds.Checkpoint, outcome: kind,
            payload: JsonSerializer.Serialize(new { change, unit, commits, findings = message, next = NextStep(runId, change) }), ct: ct);

    /// Start of a resumed change run, after the registry check: drift first (main moved since S), then, when the PR head moved to a new
    /// approved commit S2, the full check of every built unit against S2 before the next unit. Returns how the run ends, or null to go on.
    public static async Task<RunFinished?> ResumeGateAsync(FactoryServices svc, string runId, ApprovedRegistry approved, CancellationToken ct)
    {
        var drift = await RegistryApproval.DriftAsync(svc.Settings.RegistryPath, approved.Commit, ct);
        if (drift.Count > 0) return await EndAsync(svc, runId, DriftStatus, "drift", approved.Change, DriftMessage(runId, approved.Change, drift), commits: drift, ct: ct);
        if (approved.ReapprovedFrom is not { } from) return null;

        await svc.LogAsync(runId, "registry_approved", LedgerKinds.RegistryReapproved, outcome: "reapproved",
            payload: JsonSerializer.Serialize(new { change = approved.Change, pr = approved.Pr, from, to = approved.Commit }), ct: ct);
        var git = svc.RepoGits.Count > 0 && svc.RepoGits.GetValueOrDefault("Ui") is { } ui ? ui : svc.Git;
        var integration = git.IntegrationPath(runId);
        if (!Directory.Exists(integration)) return null; // nothing built yet: the next unit is the first
        var failed = (await Executors.IntegrationVerifyExecutor.RunFullCheckAsync(svc, runId, integration, ct)).Where(o => o.ExitCode != 0).ToList();
        return failed.Count == 0 ? null
            : await EndAsync(svc, runId, Status, "full_check", approved.Change, FullCheckMessage(runId, approved.Change, approved.Commit, Teams.Briefs.Failures(failed)), ct: ct);
    }

    private static async Task<RunFinished> EndAsync(FactoryServices svc, string runId, string status, string kind, string change, string message, IReadOnlyList<string>? commits = null, CancellationToken ct = default)
    {
        await LogAsync(svc, runId, kind, change, message, commits: commits, ct: ct);
        var finished = new RunFinished(runId, status, message);
        await svc.LogAsync(runId, "finalize", LedgerKinds.Run, outcome: status, payload: JsonSerializer.Serialize(finished), ct: ct);
        return finished;
    }
}
