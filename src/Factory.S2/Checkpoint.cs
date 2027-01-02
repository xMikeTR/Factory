using System.Text.Json;
using System.Text.Json.Nodes;
using Factory.Core;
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

    /// A task that stalled ("not making progress", see TeamRunner.StallReason) is pipeline trouble, not a design problem.
    public static bool IsStall(string why) => why.Contains("not making progress", StringComparison.Ordinal);

    public static string StallNextStep(string runId) =>
        $"the pipeline stalled on this unit, so the design does not need to change; start again with a new run id (the same id, {runId}, does not retry an abandoned task)";

    /// What to do about a unit failure: a stall or a used-up budget is not a design problem; anything else is fixed in the design.
    public static string UnitNextStep(string runId, string change, string why) =>
        IsStall(why) ? StallNextStep(runId)
        : BudgetAdvice.Kind(why) is { } budget ? BudgetAdvice.NextStep(budget, runId)
        : NextStep(runId, change);

    public static string UnitMessage(string runId, string change, string unit, string why) =>
        $"unit {unit} failed its gates ({UnitReport.OneLine(why)}). Earlier units stay on {Git.GitWorkspace.IntegrationBranch(runId)}. Next: {UnitNextStep(runId, change, why)}";

    public static string FullCheckMessage(string runId, string change, string commit, string findings) =>
        $"the full check of the units built so far against the re-approved design {commit[..Math.Min(10, commit.Length)]} failed ({UnitReport.OneLine(findings)}). Next: {NextStep(runId, change)}";

    public static string DriftMessage(string runId, string change, IReadOnlyList<string> commits) =>
        $"registry main has moved since this design was approved; new on main: {string.Join("; ", commits.Take(5))}{(commits.Count > 5 ? $"; and {commits.Count - 5} more" : "")}. " +
        $"Next: bring main into change/{change} (designc), re-send, approve, then re-run with --run-id {runId}";

    /// The ledger row that says why the run parked (run ledger only).
    public static async Task LogAsync(FactoryServices svc, string runId, string kind, string change, string message, string? unit = null, IReadOnlyList<string>? commits = null, CancellationToken ct = default) =>
        await svc.LogAsync(runId, "checkpoint", LedgerKinds.Checkpoint, outcome: kind,
            payload: JsonSerializer.Serialize(new { change, unit, commits, findings = message, next = kind == "unit" ? UnitNextStep(runId, change, message) : NextStep(runId, change) }), ct: ct);

    /// Start of a resumed change run, after the registry check: drift first (main moved since S), then, when the PR head moved to a new
    /// approved commit S2, the full check of every built unit against S2 before the next unit. Returns how the run ends, or null to go on.
    public static async Task<RunFinished?> ResumeGateAsync(FactoryServices svc, string runId, ApprovedRegistry approved, CancellationToken ct)
    {
        var drift = await RegistryApproval.DriftAsync(svc.Settings.Workspace.RegistryPath, approved.Commit, ct);
        if (drift.Count > 0) return await EndAsync(svc, runId, DriftStatus, "drift", approved.Change, DriftMessage(runId, approved.Change, drift), commits: drift, ct: ct);
        if (approved.ReapprovedFrom is not { } from) return null;

        // The stored plan stays: built units are never re-planned or rebuilt. It is re-stamped with S2's handover when it still fits it.
        var (planProblem, digestFrom, digestTo) = await RebasePlanAsync(svc, runId, ct);
        await svc.LogAsync(runId, "registry_approved", LedgerKinds.RegistryReapproved, outcome: "reapproved",
            payload: JsonSerializer.Serialize(new { change = approved.Change, pr = approved.Pr, from, to = approved.Commit, planDigestFrom = digestFrom, planDigestTo = digestTo }), ct: ct);
        if (planProblem is not null)
            return await EndAsync(svc, runId, Status, "replan", approved.Change, PlanMessage(runId, approved.Change, planProblem), ct: ct);
        var git = svc.RepoGits.Count > 0 && svc.RepoGits.GetValueOrDefault("Ui") is { } ui ? ui : svc.Git;
        var integration = git.IntegrationPath(runId);
        if (!Directory.Exists(integration)) return null; // nothing built yet: the next unit is the first
        var failed = (await Verify.FullCheck.RunAsync(svc, runId, integration, ct)).Where(o => o.ExitCode != 0).ToList();
        return failed.Count == 0 ? null
            : await EndAsync(svc, runId, Status, "full_check", approved.Change, FullCheckMessage(runId, approved.Change, approved.Commit, Teams.Briefs.Failures(failed)), ct: ct);
    }

    public static string PlanMessage(string runId, string change, string problem) =>
        $"the design change needs a re-plan: {problem}. Built units are not rebuilt. Next: {NextStep(runId, change)}, or re-plan the changed tasks";

    /// Checks the stored plan against the re-approved handover by structure and re-stamps it with the new id and digest. Null problem when
    /// it still fits; otherwise the tasks that no longer map (an element the design dropped) or the validator's errors, and the plan is left as it was.
    internal static async Task<(string? Problem, string? From, string? To)> RebasePlanAsync(FactoryServices svc, string runId, CancellationToken ct)
    {
        var path = svc.Settings.Workspace.PlanPath(runId);
        if (!File.Exists(path)) return (null, null, null);
        var handover = RunFiles.Handover(svc.Settings, runId);
        var plan = JsonNode.Parse(await File.ReadAllTextAsync(path, ct))!;
        var elements = handover.Elements.Select(e => e.Id.Value).ToHashSet();
        var gone = (plan["tasks"]?.AsArray() ?? []).Select(t => (Id: t?["id"]?.ToString() ?? "?",
                Missing: (t?["elements"]?.AsArray() ?? []).Select(e => e?.ToString() ?? "").Where(e => !elements.Contains(e)).ToList()))
            .Where(t => t.Missing.Count > 0).ToList();
        if (gone.Count > 0)
            return ($"task {string.Join(", ", gone.Select(t => $"{t.Id} (element {string.Join(", ", t.Missing)} is no longer in the design)"))} no longer map", null, null);
        var from = plan["handover"]?["digest"]?.ToString();
        plan["handover"] = new JsonObject { ["id"] = handover.Id, ["digest"] = handover.Digest };
        var json = plan.ToJsonString();
        // No page rule here (PageNotWritten): it is a planning-time check against the base branch. A resumed run keeps its plan, and the
        // task gate and the page check still hold the page to its placements.
        var validation = Core.Core.ValidatePlan(handover, json, svc.Settings.Workspace.RepoNames);
        if (!validation.IsValid) return ($"the stored plan no longer fits it ({string.Join("; ", validation.Errors)})", from, handover.Digest);
        await File.WriteAllTextAsync(path, json, ct);
        return (null, from, handover.Digest);
    }

    private static async Task<RunFinished> EndAsync(FactoryServices svc, string runId, string status, string kind, string change, string message, IReadOnlyList<string>? commits = null, CancellationToken ct = default)
    {
        await LogAsync(svc, runId, kind, change, message, commits: commits, ct: ct);
        var finished = new RunFinished(runId, status, message);
        await svc.LogAsync(runId, "finalize", LedgerKinds.Run, outcome: status, payload: JsonSerializer.Serialize(finished), ct: ct);
        return finished;
    }
}
