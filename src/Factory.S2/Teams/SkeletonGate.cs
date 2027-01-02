using Factory.Core;
using Microsoft.FSharp.Collections;

namespace Factory.S2.Teams;

using Core = Factory.Core.Core;

/// The `skeleton_gaps` check: a gap owned by a finished task that still throws fails the task. Pure over the run's rows and plan.
public static class SkeletonGate
{
    /// The one task that answers for a gap file: of the plan's tasks that write it for the row's element, the last in plan order
    /// (the one that builds on what the others left). Null when no task writes it.
    public static string? Owner(SkeletonRow row, IReadOnlyList<PlannedTask> plan) =>
        plan.Where(t => t.Elements.Any(e => e.Value == row.element) && t.Writes.Any(w => Core.Matches(w, row.path)))
            .Select(t => t.Id.Value).LastOrDefault();

    /// The failure message for each row this task owns whose gaps still throw, or null when none do. `read` gives the file's text in the task's worktree.
    public static string? Failure(SkeletonsFile file, IReadOnlyList<PlannedTask> plan, string taskId, string repo, Func<string, string?> read)
    {
        var lines = new List<string>();
        foreach (var row in file.rows.Where(r => r.repo == repo && Owner(r, plan) == taskId))
        {
            if (read(row.path) is not { } text) { lines.Add($"The handler skeleton `{row.path}` is missing. Keep it where the Factory put it and fill in its gaps."); continue; }
            var open = Skeletons.openGaps(ListModule.OfSeq(row.gaps.Select(g => g.id)), text);
            if (!open.IsEmpty) lines.Add(Skeletons.gapMessage(row.path, open));
        }
        return lines.Count == 0 ? null : string.Join("\n\n", lines);
    }
}
