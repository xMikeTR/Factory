using Factory.Core;
using Factory.Harness;
using Factory.Harness.Policy;
using Factory.S2.Quality;
using Microsoft.FSharp.Collections;

namespace Factory.S2.Teams;

using Core = Factory.Core.Core;

/// IC7, "touched files leave clean": the hard-rule debt the ratchet excuses is no longer excused in a file the task changed.
/// Kept apart from TeamRunner.cs, which is over the file-size limit and may not grow.
internal sealed partial class TaskLoop
{
    /// The brief's lines for existing hard debt in files the task is planned to write; null until read, null when there is none.
    private IReadOnlyList<string>? _legacyDebt;
    private IReadOnlyList<(string File, string Rule, int Count)>? _plannedDebt;
    private bool _plannedDebtRead;

    /// New violations and debt over all three edge kinds, for this task's repo. The debt in files the task changed (the diff against
    /// its base, `TaskPathsAsync`: the same set every other gate uses) comes back as `Legacy`, and blocks like a new violation.
    private async Task<AllowJudgement> AllowedAsync(EdgeReads reads, string? repo, CancellationToken ct)
    {
        var judged = (await QualityGate.AllowedJudgementAsync(svc.Git, worktree, runId, handover, repo, ct))
            .Plus(await NamespaceGate.AllowedAsync(reads, svc.Git, worktree, runId, handover, repo, ct))
            .Plus(await TsGate.AllowedAsync(reads, svc.Git, worktree, runId, handover, repo, ct));
        if (judged.DebtEdges.Count == 0) return judged;
        return new AllowJudgement(judged.New, judged.Debt) { DebtEdges = judged.DebtEdges, Legacy = judged.InTouched(await svc.Git.TaskPathsAsync(worktree, runId, ct)) };
    }

    /// Reads, once per task, the hard debt already in the project files the task is planned to write (as the integration branch has them,
    /// so a resumed task does not count its own work). Planned files are only known as write globs at brief time, so this covers
    /// project references, which are plain files; type use across assemblies and TS imports need a build or a sandbox and are
    /// caught by the gate at verify and in check_quality instead.
    private async Task EnsureLegacyDebtAsync(CancellationToken ct)
    {
        if (_plannedDebtRead) return;
        _plannedDebtRead = true;
        // Both guards, as AllowListOutcomeAsync and DebtTooBigAsync: quality off globally skips enforcement even if the repo's allow list asks.
        if (Svc.Settings.Verify.QualityPolicy is not { } policy || policy.Mode == QualityMode.Off || (policy.AllowList?.ModeFor(Repo) ?? policy.Mode) == QualityMode.Off) return;
        var found = new List<DebtFinding<object>>();
        var kindOf = QualityGate.FsOption(Repo);
        // A write glob must cover the project file itself: a project reference is judged by its exact file, so a glob over only the
        // folder's sources (not the .csproj) plans no touch of it.
        foreach (var file in (await Svc.Git.RepoFilesAsync(Worktree, ct)).Where(p => (p.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase) || p.EndsWith(".fsproj", StringComparison.OrdinalIgnoreCase))
            && task.Writes.Concat(task.TestWrites).Any(w => Core.Matches(w, p))))
            if (await Svc.Git.BaseFileAsync(Worktree, RunId, file, ct) is { } before)
                found.AddRange(AllowedEdges.violations(handover, kindOf, EdgeKind.ProjectReference, Core.ToList(CsprojEdges.Read(file, before))).Select(TouchedClean.ofEdge).Select(f => new DebtFinding<object>(f.Rule, f.File, f.Hard, f.ByFolder, f.Item)));
        // Hard-invariant debt in the source files the task is planned to write, as the integration branch has them.
        if (!handover.Invariants.IsEmpty)
            foreach (var file in (await Svc.Git.RepoFilesAsync(Worktree, ct)).Where(p => Invariants.supports(p) && task.Writes.Concat(task.TestWrites).Any(w => Core.Matches(w, p))))
                if (await Svc.Git.BaseFileAsync(Worktree, RunId, file, ct) is { } text)
                    found.AddRange(Invariants.findings(handover, kindOf, Core.ToList([Tuple.Create(file, text)])).Select(TouchedClean.ofInvariant).Where(f => f.Hard)
                        .Select(f => new DebtFinding<object>(f.Rule, f.File, f.Hard, f.ByFolder, f.Item)));
        var all = Core.ToList(found);
        _plannedDebt = [.. TouchedClean.perFile(all).Select(t => (t.Item1, t.Item2, t.Item3))];
        _tooBig = [.. TouchedClean.tooBig(all).Select(t => (t.Item1, t.Item2))];
        var advisory = (policy.AllowList?.ModeFor(Repo) ?? policy.Mode) == QualityMode.Report; // report mode blocks nothing: do not say the task must clear it
        _legacyDebt = _plannedDebt.Count == 0 ? null : [.. _plannedDebt.Select(d => advisory ? TouchedClean.advisoryLine(d.File, d.Rule, d.Count) : TouchedClean.briefLine(d.File, d.Rule, d.Count))];
    }

    private IReadOnlyList<(string File, int Count)> _tooBig = [];

    /// The scope guard: a task planned to touch a file with more existing hard debt than a task can clear is stopped before any model
    /// turn, naming the split (a cleanup change first). Only when the allow list blocks, and only on a task's first start.
    private async Task<TeamResult?> DebtTooBigAsync(bool fresh, CancellationToken ct)
    {
        if (!fresh || Svc.Settings.Verify.QualityPolicy is not { Mode: not QualityMode.Off } policy) return null;
        if ((policy.AllowList?.ModeFor(Repo) ?? policy.Mode) != QualityMode.Block) return null;
        await EnsureLegacyDebtAsync(ct);
        if (_tooBig.Count == 0) return null;
        var text = TouchedClean.splitText(ListModule.OfSeq(_tooBig.Select(t => Tuple.Create(t.File, t.Count))));
        await Svc.LogAsync(RunId, "allow_list", LedgerKinds.Verify, "split_required", System.Text.Json.JsonSerializer.Serialize(new { files = _tooBig.Select(t => new { file = t.File, findings = t.Count }) }), _teamId, _taskId, ct);
        return new TeamResult(_teamId, TeamStatus.Failed, Failure: $"{_taskId}: {text}");
    }
}
