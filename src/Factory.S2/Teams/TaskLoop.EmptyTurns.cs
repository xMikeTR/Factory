using Factory.Core;
using Factory.Harness;

namespace Factory.S2.Teams;

using Core = Factory.Core.Core;

/// Turns that cannot change anything: a test-author turn for a task whose tests are frozen, and an acting turn that
/// ended at a cap with nothing written. Kept apart from TeamRunner.cs, which is at its size limit.
internal sealed partial class TaskLoop
{
    private bool? _stallInTestAuthor; // the phase the stall count belongs to

    /// The stall count belongs to a phase: it starts again when the pen passes between test author and implementer, so
    /// one role's turn with no change never counts against the other. The same role stalling still reaches the limit.
    private void RestartStallOnPhaseChange(Phase phase)
    {
        if (_stallInTestAuthor == phase.IsTestAuthor) return;
        _stallInTestAuthor = phase.IsTestAuthor;
        _turnsWithoutChange = 0;
    }

    /// No test author can write for a task with no testWrites (its tests are frozen and Factory-owned), so its turn is
    /// skipped and the red run happens at once; it must still fail before the implementer starts. Coming back to the
    /// test author later (red run green, tests handed back, review, mutation, stash check) cannot be served by anyone, so
    /// the task stops with a plain reason instead of looping or ending as a stall.
    private async Task<TaskState> NoTestAuthorAsync(TaskState state, Progress progress, CancellationToken ct)
    {
        var firstEntry = progress.Turns == 0 && progress.VerifyAttempts == 0 && progress.ReviewRounds == 0;
        if (!firstEntry)
            return await ApplyAsync(state, TaskEvent.NewAbandon(NoTestAuthorReason(
                _lastFailures ?? (progress.OpenFindings.IsEmpty ? "the tests or checks need changing" : "review asked for changes to the tests"))), ct);

        await svc.Ledger.AppendAsync(new LedgerEvent(runId, "S2", "configurator", LedgerKinds.Configurator,
            TaskId: _taskId, TeamId: _teamId, Outcome: "SkipTestAuthor",
            Payload: System.Text.Json.JsonSerializer.Serialize(new { decider = "harness", reason = "the task has no testWrites: its tests are frozen, so no test author turn can change anything" })), ct);
        var next = await TestsDoneAsync(state, progress, ct);
        // Still waiting for the test author: the red run did not pass as evidence and nobody can change the tests.
        return next is TaskState.Ready { Item2: { IsTestAuthor: true } }
            ? await ApplyAsync(next, TaskEvent.NewAbandon(NoTestAuthorReason(_lastFailures ?? "the red run gave no evidence")), ct)
            : next;
    }

    private string NoTestAuthorReason(string why) =>
        $"{_taskId} has no testWrites, so its tests are frozen and no test author can change them, but they need changing: {why}. "
        + $"Checks: {string.Join(", ", task.Verify.Select(v => v.Name))}. Fix the checks or give the task testWrites in the design, then start a new run.";

    /// The turn ended at a cap with nothing of the task's implementation written: it is not done, so verify does not run on
    /// unchanged code and the next turn is told to write first. With work on the worktree it counts as done, as before.
    private async Task<bool> CappedWithNothingWrittenAsync(TurnSignals signals, Phase phase, CancellationToken ct)
    {
        if (!signals.Capped || signals.DoneSummary is not null) return false;
        var written = phase.IsTestAuthor
            ? (await svc.Git.ChangedPathsAsync(worktree, ct)).Any(p => task.TestWrites.Any(w => Core.Matches(w, p)))
            : (await ImplPathsAsync(ct)).Count > 0;
        if (written) return false;
        _handoff = "Your last turn ended with nothing written: it used its calls on reading and refused commands. "
            + "Write the files first (write_file), then read more only if you need to.";
        return true;
    }

    private static bool IsWeak(Finding f) => f.Category.IsWeakTests;

    /// What the next brief says after a blocking review. When the task's tests are frozen, the weak-tests findings cannot be
    /// fixed by the implementer: they are listed apart, as staying open for a designer, and the rest are the work.
    internal static string ReviewFailures(ReviewResult r)
    {
        const string head = "A reviewer who did not write this code found problems that must be fixed before the task can pass:\n";
        if (!r.TestsFrozen || !r.Blocking.Any(IsWeak)) return head + FindingLines(r.Blocking);
        return head + FindingLines(r.Blocking.Where(f => !IsWeak(f)))
            + "\n\nThe reviewer also found the tests weak:\n" + FindingLines(r.Blocking.Where(IsWeak))
            + "\nThose tests are frozen for this task (it has no testWrites): you cannot change them and need not. They stay open for a designer.";
    }

    /// The question a parked review asks. Weak tests on a frozen-tests task are the case no agent can fix: say so.
    private string ParkQuestion(Progress p)
    {
        var weak = task.TestWrites.IsEmpty && p.OpenFindings.Any(IsWeak);
        if (weak && p.OpenFindings.All(IsWeak))
            return $"Task {_taskId} passed verify, but the reviewer found its tests weak, and they are frozen (the task has no testWrites), so no agent can change them. "
                + $"Change the tests in the design, or accept the task with a note, or send it back with guidance for the implementation:\n{FindingLines(p.OpenFindings)}\nWhat now?";
        return $"Task {_taskId} still has blocking review findings after {p.ReviewRounds} rounds:\n{FindingLines(p.OpenFindings)}\n"
            + (weak ? "The weak-tests findings are about frozen tests (the task has no testWrites): they must be changed in the design.\n" : "") + "What now?";
    }
}
