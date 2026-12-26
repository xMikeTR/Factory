using Factory.Core;
using Microsoft.FSharp.Collections;

namespace Factory.S2.Teams;

using Core = Factory.Core.Core;

/// The page-code step of a task's verify, and what it does with a fault that is not this task's own: a rule broken in a file the task may
/// not write and that a task which already passed wrote goes back to that task (`OwnerFix`) instead of costing this task a verify attempt.
/// Kept apart from TeamRunner.cs, which is at its size limit.
internal sealed partial class TaskLoop
{
    private OwnerFixRequest? _ownerFix; // set when the findings belong to an earlier task: the team runner sends them there and comes back
    private NeedsDecision? _ownerPark;  // set when the owner was already sent back and the fault is still there

    /// The task's own static page check (the pages it finishes, the popup files it wrote), or the page-paths check when that finds nothing.
    /// A failing outcome whose findings all sit in files owned by an earlier task also sets `_ownerFix` (or `_ownerPark`): the caller stops there.
    private async Task<VerifyOutcome?> PageCodeAsync(int attempt, CancellationToken ct)
    {
        var plan = ListModule.OfSeq(PlanTasks());
        var found = UiPageStatic.TaskFindings(handover, task, plan, worktree, await svc.Git.TaskPathsAsync(worktree, runId, ct));
        if (found.Count == 0) return await svc.Verify.PagePathsAsync(runId, _teamId, handover, task, plan, attempt, worktree, ct);

        var foreign = found.Where(f => f.Finding.File is { } file && !task.Writes.Any(w => Core.Matches(w, file))).ToList();
        var own = found.Except(foreign).ToList();
        if (own.Count > 0)
            return new VerifyOutcome("ui page code", 1, 0, UiPageStatic.Describe(own) + (foreign.Count == 0 ? "" : "\n" + OwnerNote(foreign))
                + "\nFix the files named above; this is the static check the integration step runs again.");

        var (owner, why) = await OwnerOfAsync(foreign, ct);
        if (owner is null)
            return new VerifyOutcome("ui page code", 1, 0, UiPageStatic.Describe(foreign) + "\n" + why
                + "\nThese files are outside your write paths, so you cannot fix them here; say so in your reply.");
        return new VerifyOutcome("ui page code", 1, 0, UiPageStatic.Describe(foreign) + "\n" + OwnerNote(foreign));
    }

    private string OwnerNote(IEnumerable<(UiScreen? Screen, PageFinding Finding)> foreign) =>
        "Findings in files you may not write (" + string.Join(", ", foreign.Select(f => f.Finding.File).Distinct())
        + ") are not yours to fix: once yours are done the factory sends them back to the task that wrote them.";

    /// The earlier task that owns the foreign findings and what to do about them; sets `_ownerFix` or `_ownerPark`. A null owner says why not.
    private async Task<(PlannedTask? Owner, string Why)> OwnerOfAsync(List<(UiScreen? Screen, PageFinding Finding)> foreign, CancellationToken ct)
    {
        var first = foreign[0].Finding;
        var owners = PlanTasks().Where(t => t.Id.Value != _taskId && t.Writes.Any(w => Core.Matches(w, first.File!))).ToList();
        if (owners.Count != 1)
            return (null, owners.Count == 0 ? $"No task of the plan writes {first.File}, so no task can be sent back to fix it."
                : $"{owners.Count} tasks of the plan write {first.File} ({string.Join(", ", owners.Select(o => o.Id.Value))}), so the factory cannot tell which one to send it back to.");
        var owner = owners[0];
        var mine = foreign.Where(f => owner.Writes.Any(w => Core.Matches(w, f.Finding.File!))).Select(f => f.Finding).ToList();
        var payloads = await TaskPayloadsAsync(owner.Id.Value, ct);
        var reopened = payloads.Count(p => Core.DecodeEvent(p) is TaskEvent.Reopened);
        var state = Core.Replay(_limits, payloads);
        var team = OwnerFix.TeamOf(svc, runId, OwnTeam, owner.Id.Value);
        if (team is null) return (null, $"{owner.Id.Value}, which writes {first.File}, is in no team of this run.");
        if (state.IsFailed || (!state.IsPassed && reopened == 0))
            return (null, $"{owner.Id.Value}, which writes {first.File}, has not passed ({state.GetType().Name}), so it cannot be sent back.");

        var feedback = $"A page that uses your file {first.File} fails the static page check, and the fault is in your file:\n"
            + string.Join("\n", mine.Select(f => $"- {f.Rule}: {f.Where}{f.Detail}")) + $"\n\nFix {first.File} so it follows the page rules. Change nothing else.\n\n{PageRuleModule.section(UiLayoutCheck.HasPlaces(handover))}";
        var request = new OwnerFixRequest(owner.Id.Value, team.Id.Value, first.File!, first.Rule, feedback, Reopen: state.IsPassed && reopened < OwnerFix.MaxReopenings);
        var delivered = team.Id.Value == _teamId || await svc.Git.HasTeamAsync(runId, team.Id.Value, worktree, ct);
        if (state.IsPassed && !request.Reopen && delivered)
            _ownerPark = new NeedsDecision(
                $"{first.File} was written by {owner.Id.Value}, which passed, and breaks the page rule {first.Rule} ({first.Detail}). "
                + $"{owner.Id.Value} was already sent back once with this finding and the fault is still there, so it is not sent back again. "
                + $"Fix {first.File} by hand or change the plan, then resume.",
                task.Elements, "environment", NoOptions, null);
        else _ownerFix = request;
        return (owner, "");
    }

    /// The park (or the no-change stop of an owner fix): the park raises the decision, an owner fix leaves the state as it is, so no attempt is spent.
    private async Task<TaskState> OwnerStopAsync(TaskState state, CancellationToken ct) =>
        _ownerPark is { } park ? await ApplyAsync(state, TaskEvent.NewNeedsDecisionRaised(park), ct) : state;

    /// The stash check of a task that was sent back. Its fix is the only uncommitted change, so with that stashed the old (passing) code is back
    /// and every test passes: the check would say nothing about the fix. The tests are the ones that already showed they exercise the
    /// implementation, so the stash outcomes of the verify that sent the task to review before it was reopened stand. Null for a task never reopened.
    private async Task<List<VerifyOutcome>?> ReopenedStashAsync(CancellationToken ct)
    {
        var events = (await TaskPayloadsAsync(_taskId, ct)).Select(Core.DecodeEvent).ToList();
        var last = events.FindLastIndex(e => e is TaskEvent.Reopened);
        if (last < 0) return null;
        return events.Take(last).OfType<TaskEvent.VerifyCompleted>().Select(v => v.stashedImpl.ToList()).LastOrDefault(l => l.Any(o => o.ExitCode != 0));
    }

    private async Task<List<string>> TaskPayloadsAsync(string taskId, CancellationToken ct)
    {
        var payloads = new List<string>();
        await foreach (var e in svc.Ledger.ReadAsync(runId, ct))
            if (e.Kind == Factory.Harness.LedgerKinds.TaskEvent && e.TaskId == taskId && e.Payload is not null) payloads.Add(e.Payload);
        return payloads;
    }
}
