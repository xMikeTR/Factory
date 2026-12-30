namespace Factory.S2.Git;

/// The "commit first" guard shared by preview, replay, features and parity. Those commands render or record against a commit, so
/// uncommitted code blocks them. The registry's append-only `ledger/` files are records, not code, and they change while a run starts,
/// so when the registry lies inside the repo its ledger folder is not counted.
public static class CommitGuard
{
    /// Changed paths that should block: everything git reports except files under `<registry>/ledger/` when the registry is the repo or inside it.
    public static async Task<List<string>> BlockingPathsAsync(GitWorkspace git, string repo, string? registry, CancellationToken ct) =>
        Filter(await git.ChangedPathsAsync(repo, ct), repo, registry);

    /// Pure filter (paths as git prints them: relative to the repo, `/` separators).
    public static List<string> Filter(IEnumerable<string> changed, string repo, string? registry)
    {
        var prefix = LedgerPrefix(repo, registry);
        return prefix is null ? changed.ToList() : changed.Where(p => !Norm(p).StartsWith(prefix, Comparison)).ToList();
    }

    /// "<lead>: <up to 5 paths>[ and N more]" so the person can see what blocks.
    public static string Describe(string lead, IReadOnlyList<string> paths)
    {
        var shown = string.Join(", ", paths.Take(5));
        return paths.Count > 5 ? $"{lead} ({shown} and {paths.Count - 5} more)" : $"{lead} ({shown})";
    }

    private static StringComparison Comparison => OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private static string Norm(string p) => p.Replace('\\', '/');

    /// "ledger/" or "sub/dir/ledger/" relative to the repo; null when there is no registry or it is outside the repo.
    private static string? LedgerPrefix(string repo, string? registry)
    {
        if (registry is null) return null;
        var rel = Path.GetRelativePath(Path.GetFullPath(repo), Path.GetFullPath(registry));
        if (Path.IsPathRooted(rel)) return null; // another drive
        rel = Norm(rel).Trim('/');
        if (rel == ".." || rel.StartsWith("../", StringComparison.Ordinal)) return null;
        return rel is "" or "." ? "ledger/" : rel + "/ledger/";
    }
}
