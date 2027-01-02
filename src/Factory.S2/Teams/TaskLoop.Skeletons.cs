using System.Text.Json;
using Factory.Core;
using Factory.Harness;
using Microsoft.FSharp.Collections;
using Microsoft.FSharp.Core;

namespace Factory.S2.Teams;

/// Skeleton handlers (codegen.skeletons) in the task's brief and gates. Kept apart from TeamRunner.cs, which may not grow.
internal sealed partial class TaskLoop
{
    private SkeletonsFile? _skeletons;
    private bool _skeletonsRead;

    private SkeletonsFile? Skeletons_()
    {
        if (!_skeletonsRead) { _skeletons = SkeletonSeed.Load(Svc.Settings.Workspace.RunDir(RunId)); _skeletonsRead = true; }
        return _skeletons;
    }

    /// The brief's section on the gap files of this task's elements; null when there are none, so a run without skeletons briefs as before.
    private string? SkeletonSection()
    {
        if (Skeletons_() is not { } file) return null;
        var rows = file.rows.Where(r => r.repo == (Repo ?? ".")).Select(r => Tuple.Create(r.path, r.element, r.iface,
            ListModule.OfSeq(r.gaps.Select(g => Tuple.Create(g.id, g.refs))), r.note is { } n ? FSharpOption<string>.Some(n) : FSharpOption<string>.None));
        var section = Skeletons.briefSection(ListModule.OfSeq(rows), ListModule.OfSeq(task.Elements.Select(e => e.Value)));
        return FSharpOption<string>.get_IsSome(section) ? section.Value : null;
    }

    /// `skeleton_gaps`: the gap files this task owns may not still throw their marker.
    private async Task<VerifyOutcome?> SkeletonOutcomeAsync(int attempt, CancellationToken ct)
    {
        if (Skeletons_() is not { } file) return null;
        var started = DateTime.UtcNow;
        var failure = SkeletonGate.Failure(file, PlanTasks(), _taskId, Repo ?? ".", p =>
            File.Exists(Path.Combine(Worktree, p)) ? File.ReadAllText(Path.Combine(Worktree, p)) : null);
        await Svc.LogAsync(RunId, "skeleton_gaps", LedgerKinds.Verify, failure is null ? "clean" : "blocked", JsonSerializer.Serialize(new { attempt }), _teamId, _taskId, ct);
        return failure is null ? null : new VerifyOutcome("skeleton_gaps", 1, (long)(DateTime.UtcNow - started).TotalMilliseconds, failure);
    }
}
