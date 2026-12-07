using System.Text.Json;
using Factory.Core;
using Factory.Harness;
using Factory.S2.Git;

namespace Factory.S2;

/// `factory-s2 unit drop <run> <unit>`: ship a change without one unit. The unit's commits on the change branch are reverted
/// (new commits, newest first, never a history rewrite), the later units' gates run again on the result, the PR body's unit
/// table says "dropped", the branch is pushed and a `unit_dropped` row is ledgered. Holding is doing nothing; fixing the unit
/// is a resume of the same run (`factory-s2 run --run-id <run>`) or a repair, both on the same branch.
public static class UnitDrop
{
    public sealed record Result(string? Refusal, IReadOnlyList<string> Reverted, IReadOnlyList<UnitReport.UnitGate> Regated, bool PrUpdated, bool Pushed, bool AlreadyDropped)
    {
        public static Result Refused(string why) => new(why, [], [], false, false, false);
    }

    /// `host` is the run's PR host (null in a dry run: nothing merged remotely, nothing pushed). `merged` asks that host about the PR.
    public static async Task<Result> RunAsync(FactoryServices svc, string runId, string unitId, IMergedPullRequests? host, bool push, CancellationToken ct)
    {
        if (!File.Exists(svc.Settings.HandoverCopyPath(runId)) || !File.Exists(svc.Settings.PlanPath(runId)))
            return Result.Refused($"no run {runId} with a handover and plan in {svc.Settings.StateDir}");
        var handover = svc.LoadHandover(runId);
        var ordered = Units.ordered(handover).ToList();
        var unit = ordered.FirstOrDefault(u => u.Id == unitId);
        if (unit is null)
            return Result.Refused($"unit {unitId} is not in run {runId}" + (ordered.Count == 0 ? " (its handover has no units)" : $" (units: {string.Join(", ", ordered.Select(u => u.Id))})"));

        var branch = GitWorkspace.IntegrationBranch(runId);
        var baseBranch = svc.Settings.BaseBranch;
        var rows = new List<LedgerEvent>();
        await foreach (var e in svc.Ledger.ReadAsync(runId, ct)) rows.Add(e);

        if (rows.Any(e => e is { Kind: LedgerKinds.Merge, Stage: "close", Outcome: "merged" })
            || (host is not null && await host.MergedPullRequestAsync(branch, ct) is not null)
            || await svc.Git.UnitMergedAsync(runId, baseBranch, unitId, ct))
            return Result.Refused($"the PR of {branch} is already merged: dropping a unit now is a new change on {baseBranch}, not a drop");

        var alreadyDropped = UnitReport.Dropped(rows).Contains(unitId);
        IReadOnlyList<string> reverted = [];
        var regated = new List<UnitReport.UnitGate>();
        if (!alreadyDropped)
        {
            await svc.Git.EnsureIntegrationAsync(runId, baseBranch, ct);
            if (await svc.Git.IntegrationDirtyAsync(runId, ct))
                return Result.Refused($"the worktree of {branch} has uncommitted changes: commit or discard them first");
            var shas = await svc.Git.UnitCommitsAsync(runId, baseBranch, unitId, ct);
            var (done, conflict) = await svc.Git.RevertAsync(runId, shas, ct);
            if (conflict is not null)
                return Result.Refused($"reverting {conflict[..Math.Min(10, conflict.Length)]} conflicts (a later unit builds on it); nothing was reverted. Fix the unit on {branch} with a resume, or hold");
            reverted = done;
            regated.AddRange(await RegateLaterUnitsAsync(svc, runId, handover, unit, rows, ct));
            await svc.LogAsync(runId, UnitReport.Stage, LedgerKinds.UnitDropped, outcome: "dropped",
                payload: JsonSerializer.Serialize(new { run = runId, unit = unitId, reverted = done }), ct: ct);
        }

        var section = await UnitReport.SectionAsync(svc.Ledger, runId, handover, ct);
        var updated = svc.PullRequests is IEditablePullRequests editable
            && await editable.EditBodyAsync(branch, body => UnitReport.ReplaceSection(body, section), ct);
        var pushed = false;
        if (push)
        {
            await svc.Git.PushAsync(branch, ct);
            pushed = true;
        }
        return new Result(null, reverted, regated, updated, pushed, alreadyDropped);
    }

    /// Each later unit that was built runs its tasks' verify entries again on the branch as it is now; one fresh `unit_gate` row each.
    private static async Task<List<UnitReport.UnitGate>> RegateLaterUnitsAsync(FactoryServices svc, string runId, Handover handover, HandoverUnit dropped, List<LedgerEvent> rows, CancellationToken ct)
    {
        var built = UnitReport.Gates(rows);
        var tasks = svc.LoadValidatedPlan(runId).Plan.Tasks;
        var worktree = svc.Git.IntegrationPath(runId);
        var gates = new List<UnitReport.UnitGate>();
        foreach (var unit in Units.ordered(handover).Where(u => u.Order > dropped.Order || (u.Order == dropped.Order && string.CompareOrdinal(u.Id, dropped.Id) > 0)))
        {
            if (!built.ContainsKey(unit.Id)) continue; // never built: nothing to re-check
            var mine = tasks.Where(t => t.Unit is { } x && x.Value == unit.Id).ToList();
            if (mine.Count == 0) continue;
            string? failure = null;
            foreach (var task in mine)
            {
                var outcomes = await svc.Verify.RunTaskAsync(runId, "integration", task, 1, worktree, ct, stage: "unit_regate");
                if (outcomes.FirstOrDefault(o => o.ExitCode != 0) is { } bad) { failure = $"{task.Id.Value}: {bad.Name} failed (exit {bad.ExitCode}) after dropping {dropped.Id}"; break; }
            }
            var outcome = failure is null ? "passed" : "failed";
            await svc.LogAsync(runId, UnitReport.Stage, LedgerKinds.UnitGate, outcome: outcome, payload: UnitReport.Payload(unit, mine, failure), ct: ct);
            gates.Add(new UnitReport.UnitGate(unit.Id, unit.Order, outcome, mine.Count, mine.Sum(t => t.Verify.Length), failure));
        }
        return gates;
    }
}
