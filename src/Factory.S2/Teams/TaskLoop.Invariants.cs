using System.Text.Json;
using Factory.Core;
using Factory.Harness;
using Factory.Harness.Policy;
using Factory.S2.Quality;
using Factory.S2.Verify;

namespace Factory.S2.Teams;

/// The design's invariants (`invariants.json`) in the task's gates. Kept apart from TeamRunner.cs, which may not grow.
internal sealed partial class TaskLoop
{
    /// The design's two rulebooks over the task's diff, in order: the allow list, then the invariants. The first that fails is the outcome.
    private async Task<VerifyOutcome?> DesignOutcomeAsync(int attempt, EdgeReads reads, CancellationToken ct) =>
        await AllowListOutcomeAsync(attempt, reads, ct) ?? await InvariantOutcomeAsync(attempt, ct) ?? await SkeletonOutcomeAsync(attempt, ct);

    /// Findings of the invariants the task adds (ratchet against the integration branch). Same mode as the allow list: report logs and lets the
    /// task through, block fails verify on a new hard finding. Soft findings are advisory in every mode: ledgered, never blocking.
    private async Task<VerifyOutcome?> InvariantOutcomeAsync(int attempt, CancellationToken ct)
    {
        if (handover.Invariants.IsEmpty || Svc.Settings.Verify.QualityPolicy is not { Mode: not QualityMode.Off } policy) return null;
        var started = DateTime.UtcNow;
        var repo = Repo;
        var mode = policy.AllowList?.ModeFor(repo) ?? policy.Mode;
        if (mode == QualityMode.Off) return null;
        var found = await InvariantGate.TaskAsync(Svc.Git, Worktree, RunId, handover, repo, ct);
        var block = mode == QualityMode.Block && (found.Hard.Count > 0 || found.Legacy.Count > 0);
        if (found.New.Count == 0 && found.Legacy.Count == 0)
        {
            if (mode == QualityMode.Report) await Svc.LogAsync(RunId, "invariants", LedgerKinds.Verify, "clean", JsonSerializer.Serialize(new { attempt, debt = found.Debt.Count }), _teamId, _taskId, ct);
            return null;
        }
        await Svc.LogAsync(RunId, "invariants", LedgerKinds.Verify, block ? "blocked" : "reported",
            JsonSerializer.Serialize(new
            {
                attempt, repo = repo ?? ".", mode = mode == QualityMode.Block ? "block" : "report", debt = found.Debt.Count,
                violations = found.New.Select(f => new { invariant = f.Invariant.Id, severity = Invariants.severityName(f.Invariant.Severity), file = f.File, line = f.Line, origin = "translation_error" })
                    .Concat(found.Legacy.Select(f => new { invariant = f.Invariant.Id, severity = Invariants.severityName(f.Invariant.Severity), file = f.File, line = f.Line, origin = "existing_debt_in_touched_file" }))
            }), _teamId, _taskId, ct);
        return block
            ? new VerifyOutcome("invariants", 1, (long)(DateTime.UtcNow - started).TotalMilliseconds,
                "The change breaks invariants the design owns (translation_error: the code must follow the design). Fix each one by its Fix line:\n"
                + string.Join("\n\n", InvariantGate.BlockingLines(found)))
            : null;
    }

    /// check_quality's lines for the same ratchet: new hard findings and, marked advisory, the soft ones.
    private async Task<List<string>> InvariantLinesAsync(CancellationToken ct)
    {
        var found = await InvariantGate.TaskAsync(Svc.Git, Worktree, RunId, handover, Repo, ct);
        return [.. InvariantGate.BlockingLines(found), .. InvariantGate.Lines(found.Soft).Select(l => "(advisory) " + l)];
    }
}
