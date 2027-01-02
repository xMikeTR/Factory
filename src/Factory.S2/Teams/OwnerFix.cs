using System.Text.Json;
using Factory.Core;
using Factory.Harness;

namespace Factory.S2.Teams;

using Core = Factory.Core.Core;

/// A fault found by one task's page check, in a file an earlier task wrote. `Reopen` is false when the owner is already open (a resume) or
/// only its fix is still to be delivered to this team.
public sealed record OwnerFixRequest(string OwnerTaskId, string OwnerTeamId, string File, string Rule, string Feedback, bool Reopen);

/// Runs one task, and when its page check finds a fault that belongs to a task which already passed, runs that task again first.
///
/// The owner is always earlier than the page task in the plan: in the same team (same worktree) or in a team of an earlier wave, whose
/// worktree and branch are still there. So the fix needs no wave step: the owner is reopened (`TaskEvent.Reopened`, ledgered), runs its own
/// loop (tests, verify, review), is merged, and the page task goes on from the verify it was in, its own uncommitted work kept.
/// No verify attempt or turn of the page task is spent, because it never applied an event for the fault that is not its own.
internal static class OwnerFix
{
    /// How often a task that passed may be sent back for this check in one run. A second time says the owner cannot fix it: a person decides.
    public const int MaxReopenings = 1;

    public static async Task<TeamResult?> RunTaskAsync(FactoryServices svc, Handover handover, string runId, Team team, PlannedTask task,
        string worktree, IReadOnlyList<TestResult>? baseline, IReadOnlyDictionary<string, DecisionAnswer> answers, CancellationToken ct)
    {
        while (true)
        {
            // Work set aside for an owner's run that was cut short comes back before the task looks at its own files.
            await svc.Git.RestoreStashAsync(worktree, AsideKey(runId, team.Id.Value), ct);
            var stop = await new TaskLoop(svc, handover, runId, team, task, worktree, baseline).RunAsync(answers, ct);
            if (stop is not { Status: TeamStatus.NeedsOwnerFix, OwnerFix: { } fix }) return stop;
            if (await FixAsync(svc, handover, runId, team, task, worktree, baseline, fix, answers, ct) is { } halted) return halted;
        }
    }

    /// The team of the plan that holds `taskId`: the page's own team first, then the dispatch.
    public static Team? TeamOf(FactoryServices svc, string runId, Team own, string taskId) =>
        own.Tasks.Any(t => t.Id.Value == taskId) ? own
            : File.Exists(svc.Settings.Workspace.PlanPath(runId)) ? RunFiles.Dispatch(svc.Settings, runId).Waves.SelectMany(w => w.Teams).FirstOrDefault(t => t.Tasks.Any(x => x.Id.Value == taskId)) : null;

    private static string AsideKey(string runId, string teamId) => $"{runId}/{teamId}-aside";

    /// Reopen the owner (when it is not open yet), run it to Passed, and bring its fix to the page task's worktree. Null when that worked;
    /// otherwise the owner's own stop (a question, a failure, the usage limit), which stops the page task's team the same way.
    private static async Task<TeamResult?> FixAsync(FactoryServices svc, Handover handover, string runId, Team team, PlannedTask page, string worktree,
        IReadOnlyList<TestResult>? baseline, OwnerFixRequest fix, IReadOnlyDictionary<string, DecisionAnswer> answers, CancellationToken ct)
    {
        var ownerTeam = TeamOf(svc, runId, team, fix.OwnerTaskId)!;
        var owner = ownerTeam.Tasks.First(t => t.Id.Value == fix.OwnerTaskId);
        var sameTeam = ownerTeam.Id.Value == team.Id.Value;
        if (fix.Reopen) await ReopenAsync(svc, runId, page, owner, ownerTeam, fix, ct);

        var state = Core.Replay(svc.Settings.Tasks.TaskLimits, await PayloadsAsync(svc, runId, owner.Id.Value, ct));
        if (!state.IsPassed)
        {
            var ownerWorktree = sameTeam ? worktree : await svc.Git.EnsureTeamAsync(runId, ownerTeam.Id.Value, ct);
            await using var aside = sameTeam ? await AsideAsync(svc, runId, team.Id.Value, page, worktree, ct) : null;
            if (await new TaskLoop(svc, handover, runId, ownerTeam, owner, ownerWorktree, sameTeam ? baseline : null).RunAsync(answers, ct) is { } stop) return stop;
        }
        if (sameTeam) return null;
        await svc.Git.MergeTeamAsync(runId, ownerTeam.Id.Value, ct);
        await using (await AsideAsync(svc, runId, team.Id.Value, page, worktree, ct))
            await svc.Git.MergeTeamIntoAsync(runId, ownerTeam.Id.Value, worktree, team.Id.Value, ct);
        return null;
    }

    /// The reason row (read by `explain`), then the event: a kill between the two reopens the owner once more on resume, with the same feedback.
    private static async Task ReopenAsync(FactoryServices svc, string runId, PlannedTask page, PlannedTask owner, Team ownerTeam, OwnerFixRequest fix, CancellationToken ct)
    {
        await svc.LogAsync(runId, "owner_fix", LedgerKinds.TaskReopened, outcome: "reopened",
            payload: JsonSerializer.Serialize(new { owner = owner.Id.Value, page = page.Id.Value, file = fix.File, rule = fix.Rule, feedback = fix.Feedback }),
            teamId: ownerTeam.Id.Value, taskId: owner.Id.Value, ct: ct);
        var ev = TaskEvent.NewReopened(fix.Feedback);
        var next = Core.Transition(svc.Settings.Tasks.TaskLimits, Core.Replay(svc.Settings.Tasks.TaskLimits, await PayloadsAsync(svc, runId, owner.Id.Value, ct)), ev);
        await svc.Ledger.AppendAsync(new LedgerEvent(runId, "S2", "task", LedgerKinds.TaskEvent, TaskId: owner.Id.Value, TeamId: ownerTeam.Id.Value,
            Element: owner.Elements.Select(e => e.Value).FirstOrDefault(), Outcome: next.GetType().Name, Payload: Core.EncodeEvent(ev)), ct);
    }

    /// The page task's own uncommitted work, copied aside (the factory's stash, not git's) so the owner's loop starts on a clean tree and
    /// scope enforcement cannot revert it. Anything else changed in the tree is not the page task's and is reverted.
    private static async Task<IAsyncDisposable> AsideAsync(FactoryServices svc, string runId, string teamId, PlannedTask page, string worktree, CancellationToken ct)
    {
        var changed = await svc.Git.ChangedPathsAsync(worktree, ct);
        var mine = changed.Where(p => page.Writes.Concat(page.TestWrites).Any(w => Core.Matches(w, p))).ToList();
        if (changed.Except(mine).ToList() is { Count: > 0 } other) await svc.Git.RevertPathsAsync(worktree, other, ct);
        return await svc.Git.StashImplAsync(worktree, mine, AsideKey(runId, teamId), ct);
    }

    private static async Task<List<string>> PayloadsAsync(FactoryServices svc, string runId, string taskId, CancellationToken ct)
    {
        var payloads = new List<string>();
        await foreach (var e in svc.Ledger.ReadAsync(runId, ct))
            if (e.Kind == LedgerKinds.TaskEvent && e.TaskId == taskId && e.Payload is not null) payloads.Add(e.Payload);
        return payloads;
    }
}
