namespace Factory.S2;

/// Two branches of one run changed the same lines, and git could not merge them. `Into` is what `Branch` was merged into (a branch name or "integration"),
/// `Worktree` the folder the merge was tried in, `Flag` the option the person's merge there needs, `Files` the unmerged paths.
public sealed record MergeConflict(string Branch, string Into, string Worktree, string Flag, IReadOnlyList<string> Files);

/// A merge that stopped on a content conflict (unmerged paths), as opposed to any other merge failure. The merge was aborted: no merge state is left.
public sealed class MergeConflictException(MergeConflict conflict, string message) : InvalidOperationException(message)
{
    public MergeConflict Conflict => conflict;

    public static MergeConflict? In(Exception? e) => e switch { null => null, MergeConflictException m => m.Conflict, _ => In(e.InnerException) };
}
