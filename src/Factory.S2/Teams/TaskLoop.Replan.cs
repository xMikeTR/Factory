using System.Text.Json;
using Factory.Core;
using Factory.Harness;

namespace Factory.S2.Teams;

using Core = Factory.Core.Core;

/// At most one plan turn per failed verify, whatever configurator routes the turns. A plan turn changes neither the turn
/// count's meaning nor the verify count, so a router that says "plan" because verify failed twice would say it again
/// every turn until the turn budget was gone and the implementer never ran. Kept apart from TeamRunner.cs, which is at its size limit.
internal sealed partial class TaskLoop
{
    private async Task<ConfiguratorDecision> DecideAsync(Progress progress, CancellationToken ct)
    {
        var planned = await PlannedSinceVerifyAsync(ct); // from the ledger each turn, so a restarted loop knows too
        var decision = await svc.Configurator.DecideAsync(new TurnContext(
            _taskId, progress.Turns, progress.VerifyAttempts, _approachNote is not null, _lastVerifyFailed, _turnsWithoutChange, planned), ct);
        if (decision.Kind != TurnKind.Plan || !planned) return decision;
        return new(TurnKind.Act, _lastVerifyFailed ? ModelTier.Frontier : decision.Tier,
            $"already planned since the last verify, so this turn acts on the plan; a second plan turn would change nothing ({decision.DecidedBy} asked to plan: {decision.Reason})",
            "harness");
    }

    /// True when a plan turn that produced an approach note ran after the task's last verify, review round, return to the test
    /// author or reopen. A plan turn killed before its row was written does not count (nothing was planned).
    private async Task<bool> PlannedSinceVerifyAsync(CancellationToken ct) =>
        ReplanHistory.PlannedSinceVerify(await ReadTaskRowsAsync(ct));

    private async Task<List<LedgerEvent>> ReadTaskRowsAsync(CancellationToken ct)
    {
        var rows = new List<LedgerEvent>();
        await foreach (var e in svc.Ledger.ReadAsync(runId, ct))
            if (e.TaskId == _taskId && e.Kind is LedgerKinds.TaskEvent or LedgerKinds.Turn) rows.Add(e);
        return rows;
    }
}

/// The fold over a task's ledger rows (in order) behind "already planned since the last verify".
public static class ReplanHistory
{
    public static bool PlannedSinceVerify(IEnumerable<LedgerEvent> rows)
    {
        var planned = false;
        foreach (var e in rows)
        {
            if (e.Payload is null) continue;
            if (e.Kind == LedgerKinds.Turn)
            {
                if (e.Stage == "task_plan" && JsonDocument.Parse(e.Payload) is var d && d.RootElement.TryGetProperty("note", out _)) planned = true;
            }
            else if (e.Kind == LedgerKinds.TaskEvent)
                switch (Core.DecodeEvent(e.Payload))
                {
                    // Each of these gives the next turn something new to act on (failures, findings, feedback, a new phase).
                    case TaskEvent.VerifyCompleted or TaskEvent.Reopened or TaskEvent.ReturnedToTestAuthor
                        or TaskEvent.ReviewCompleted or TaskEvent.ReviewGuided or TaskEvent.TestsAuthored:
                        planned = false;
                        break;
                }
        }
        return planned;
    }
}
