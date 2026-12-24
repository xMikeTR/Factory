namespace Factory.Harness.Registry;

/// The files under tests/acceptance/** in a worktree, hashed the way Designc hashed them at freeze time.
public static class AcceptanceFiles
{
    /// The Factory's seed record of a spec sits beside it, as `<spec path>.seed.json` (see AcceptanceSeed). It is not a spec: never hashed
    /// as one, never drift, and its name matches no test runner's pattern.
    public const string RecordSuffix = ".seed.json";

    public static bool IsRecord(string path) => path.EndsWith(RecordSuffix, StringComparison.Ordinal);

    public static IReadOnlyList<(string Path, string Hash)> Hashes(string worktree)
    {
        var root = Path.Combine(worktree, "tests", "acceptance");
        if (!Directory.Exists(root)) return [];
        return Directory.GetFiles(root, "*", SearchOption.AllDirectories).Where(f => !IsRecord(f))
            .Select(f => (Path.GetRelativePath(worktree, f).Replace('\\', '/'), DesigncHandoverReader.Hash16(File.ReadAllText(f))))
            .OrderBy(x => x.Item1, StringComparer.Ordinal)
            .ToList();
    }
}
