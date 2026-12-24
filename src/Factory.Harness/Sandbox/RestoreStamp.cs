using System.Collections.Concurrent;

namespace Factory.Harness.Sandbox;

/// What the last successful restore of a worktree restored from: a hash of the files `RestoreGate` read (package files, lockfiles, projects).
/// A fast check may skip a restore whose inputs are the same and whose results are still on disk; verify never does (it restores as before).
public static class RestoreStamp
{
    private static readonly ConcurrentDictionary<string, string> Stamps = new();

    public static void Record(string worktree, RestorePlan plan)
    {
        if (plan.Stamp is { } stamp) Stamps[Path.GetFullPath(worktree)] = stamp;
    }

    /// True when this worktree was restored from exactly these inputs and what a restore leaves behind is still there.
    public static bool IsCurrent(string worktree, RestorePlan plan)
    {
        var root = Path.GetFullPath(worktree);
        if (plan.Stamp is null || !Stamps.TryGetValue(root, out var last) || last != plan.Stamp) return false;
        if (plan.NpmDirs.Any(d => !Directory.Exists(Path.Combine(root, d, "node_modules")))) return false;
        return plan.Projects.All(p => File.Exists(Path.Combine(root, Path.GetDirectoryName(p) ?? "", "obj", "project.assets.json")));
    }
}
