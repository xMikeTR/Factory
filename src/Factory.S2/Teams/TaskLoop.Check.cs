using Factory.Core;
using Factory.Harness;
using Factory.Harness.Policy;
using Factory.S2.Quality;

namespace Factory.S2.Teams;

/// What `check_quality` answers the Implementer. Kept apart from TeamRunner.cs, which is at its size limit.
internal sealed partial class TaskLoop
{
    /// The acting turn's check session (repeats, shared reads); null outside an acting turn.
    /// Held as the session's check delegate, not the session: the acting turn owns and disposes the session (RunActAsync).
    private Func<Func<EdgeReads, CancellationToken, Task<string>>, CancellationToken, Task<string>>? _check;

    /// Opens the acting turn's check session and points `_check` at it; the caller owns and disposes the session.
    private CheckSession OpenCheck(string worktree, TurnBudget budget, CancellationToken ct)
    {
        var check = new CheckSession(svc.Git, worktree, budget, _ => NewReads(ct));
        _check = check.CheckAsync;
        return check;
    }

    /// The same ratchet verify applies (and the UI guard's findings), so nothing surprises the agent there, plus the paths changed outside
    /// the writable ones (which verify would revert). Unchanged code is not checked again (CheckSession). The parts run side by side under
    /// one 3 s budget of checking, not counting sandbox setup; a part that does not finish is named as not run and left to verify,
    /// so a slow check never holds the turn (and the prompt cache).
    private Task<string> FastFindingsAsync(IReadOnlyList<PathPattern> writable, CancellationToken ct) =>
        _check is { } check
            ? check((reads, c) => ComputeFindingsAsync(writable, reads, c), ct)
            : ComputeOnceAsync(writable, ct);

    private async Task<string> ComputeOnceAsync(IReadOnlyList<PathPattern> writable, CancellationToken ct)
    {
        await using var reads = NewReads(ct);
        return await ComputeFindingsAsync(writable, reads, ct);
    }

    private async Task<string> ComputeFindingsAsync(IReadOnlyList<PathPattern> writable, EdgeReads reads, CancellationToken ct)
    {
        var policy = Svc.Settings.QualityPolicy;
        var parts = new List<FastCheck.Part>
        {
            new("scope", async c => (await Svc.Git.ChangedPathsAsync(Worktree, c)).Where(p => !InScope(p, writable)).Select(p => $"- {p} is outside your write paths; verify reverts it").ToList()),
            new("ui", async c => (await UiViolationsAsync(c)).Select(UiLine).ToList()),
        };
        if (policy is { Mode: not QualityMode.Off })
        {
            parts.Add(new("quality", async c => await QualityLinesAsync(policy, reads, c)));
            parts.Add(new("allow_list", async c => (await AllowedAsync(reads, Repo, c)).New.Select(v => AllowedEdges.explain(handover, v)).ToList()));
            if (!handover.Invariants.IsEmpty && (policy.AllowList?.ModeFor(Repo) ?? policy.Mode) != QualityMode.Off) parts.Add(new("invariants", async c => await InvariantLinesAsync(c)));
        }
        if (Svc.Settings.FileSizeRule.Mode != QualityMode.Off)
            parts.Add(new("file_size", async c => await FileSizeLinesAsync(writable, c)));
        if (Svc.Settings.CodegenHandWritten != QualityMode.Off)
            parts.Add(new("generated_boundary", async c => (await BoundaryFindingsAsync(c) ?? []).Select(f => GeneratedBoundary.line(f)).ToList()));
        // awaited, not ContinueWith(OnlyOnRanToCompletion): that turned a fault in a part into a bare TaskCanceledException.
        var found = await FastCheck.RunAsync(parts, FastCheck.DefaultBudget, ct, reuseRestore: true);
        return found == "no findings" ? "" : found;
    }
}
