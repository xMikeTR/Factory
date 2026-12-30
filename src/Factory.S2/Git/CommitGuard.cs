namespace Factory.S2.Git;

/// The "commit first" guard shared by preview, replay, features and parity. Those commands render or record against a commit, so
/// uncommitted code blocks them. The registry's append-only `ledger/` files are records, not code, and they change while a run starts,
/// so when the registry lies inside the repo its ledger folder is not counted.
public static class CommitGuard
{
    /// Changed paths that should block: everything git reports except files under `<registry>/ledger/` when the registry is the repo or inside it.
    /// Git reports paths from the worktree's top level, so the ledger prefix is worked out from there, not from `repo`, which may be a
    /// subfolder. Renames are off: a file moved into the ledger shows its deleted source too, and that source still blocks.
    /// A registry reached through a symlink is resolved the way git sees it, so its ledger is still recognised.
    public static async Task<List<string>> BlockingPathsAsync(GitWorkspace git, string repo, string? registry, CancellationToken ct)
    {
        var top = await git.TopLevelAsync(repo, ct);
        if (registry is not null && await GitWorkspace.RealFolderAsync(registry, ct) is { } real)
            registry = Path.Combine(real.Top, real.Prefix);
        return Filter(await git.ChangedPathsAsync(repo, ct, noRenames: true), top, registry);
    }

    /// Pure filter. `changed` are paths exactly as git prints them (relative to `root`, `/` separators); they are compared as given,
    /// since a `\` in a git path is part of a file name on Unix. Only the prefix, built from file-system paths, is normalised.
    public static List<string> Filter(IEnumerable<string> changed, string root, string? registry)
    {
        var prefix = LedgerPrefix(root, registry);
        return changed.Where(p => !IsLedgerRecord(p) && (prefix is null || !p.StartsWith(prefix, Comparison))).ToList();
    }

    /// A `.jsonl` file directly in a folder named `ledger` is a registry record wherever it sits, so it never blocks, even when the
    /// registry path given does not match the repo (another casing, a mapped drive, a junction).
    private static bool IsLedgerRecord(string p)
    {
        var parts = p.Split('/');
        return parts.Length >= 2 && parts[^2].Equals("ledger", Comparison) && parts[^1].EndsWith(".jsonl", Comparison);
    }

    /// "<lead>: <up to 5 paths>[ and N more]" so the person can see what blocks.
    public static string Describe(string lead, IReadOnlyList<string> paths)
    {
        var shown = string.Join(", ", paths.Take(5).Select(Printable));
        return paths.Count > 5 ? $"{lead} ({shown} and {paths.Count - 5} more)" : $"{lead} ({shown})";
    }

    /// Control characters in a file name are shown escaped, so one name cannot split or hide the message.
    private static string Printable(string p) =>
        p.Any(char.IsControl) ? string.Concat(p.Select(c => char.IsControl(c) ? $"\\x{(int)c:x2}" : c.ToString())) : p;

    private static StringComparison Comparison => OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private static string Norm(string p) => Path.DirectorySeparatorChar == '/' ? p : p.Replace(Path.DirectorySeparatorChar, '/');

    /// "ledger/" or "sub/dir/ledger/" relative to the repo; null when there is no registry or it is outside the repo.
    private static string? LedgerPrefix(string root, string? registry)
    {
        if (registry is null) return null;
        var rel = Path.GetRelativePath(Path.GetFullPath(root), Path.GetFullPath(registry));
        if (Path.IsPathRooted(rel)) return null; // another drive
        rel = Norm(rel).Trim('/');
        if (rel == ".." || rel.StartsWith("../", StringComparison.Ordinal)) return null;
        return rel is "" or "." ? "ledger/" : rel + "/ledger/";
    }
}
