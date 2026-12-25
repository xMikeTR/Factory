using System.Text.Json;
using Factory.Harness;
using Factory.Harness.Registry;

namespace Factory.S2;

/// The park for a merge conflict between two branches of the run: what clashes, where, and what the person does before the same run id goes on.
/// Nothing is merged for them and nothing goes to a model: the person's own merge is what the resumed run finds (the branch is then already in).
public static class MergeConflictStop
{
    /// The steps, in order: merge in the folder, fix the files, add only those files, commit, resume.
    public static string Message(IReadOnlyList<MergeConflict> conflicts, string resume) =>
        "Merge conflict: " + string.Join(" ", conflicts.Select(Clash))
        + " Nothing is lost: both branches are unchanged and no merge is left half done."
        + " Next: " + string.Join(" Also: ", conflicts.Select(Steps))
        + $" Then {(resume.StartsWith("re-run", StringComparison.Ordinal) ? resume : "run `" + resume + "`")} (the same run id); finished tasks are not redone."
        + " Resuming without that merge parks here again with the same reason.";

    private static string Clash(MergeConflict c) =>
        $"{c.Branch} and {c.Into} both changed {(c.Files.Count == 1 ? "this file" : "these files")} and git cannot combine them: {string.Join(", ", c.Files)}.";

    private static string Steps(MergeConflict c) =>
        $"in `{c.Worktree}` run `git merge {c.Flag} {c.Branch}`, fix the conflict markers in {string.Join(", ", c.Files)}, "
        + $"`git add` those files (only those), `git commit --no-edit`.";

    /// Writes the attempt's `dispatch` row with outcome `merge_conflict` (read by `explain`; the run ledger's own) and returns the message the run ends with.
    /// A wave is parked once per attempt, so there is one row per attempt.
    public static async Task<string> LogAsync(ILedger ledger, string runId, IReadOnlyList<MergeConflict> conflicts, CancellationToken ct, string? alsoInWave = null)
    {
        var started = new List<LedgerEvent>();
        await foreach (var e in ledger.ReadAsync(runId, ct)) if (e.Kind == LedgerKinds.RunStarted) started.Add(e);
        var message = Message(conflicts, ResumeCommand.Line(started, runId))
            + (string.IsNullOrEmpty(alsoInWave) ? "" : " Also in this wave: " + alsoInWave + ".");
        await ledger.AppendAsync(new LedgerEvent(runId, "S2", "wave", LedgerKinds.Dispatch, Outcome: MergeConflictOutcome,
            Payload: JsonSerializer.Serialize(new { conflicts = conflicts.Select(c => new { c.Branch, c.Into, c.Worktree, c.Files }), next = message })), ct);
        return message;
    }

    public const string MergeConflictOutcome = "merge_conflict";
}
