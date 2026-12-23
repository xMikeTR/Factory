namespace Factory.Harness.Sandbox;

/// One restore at a time per worktree. The edge reads and the quality gate of one task each start a sandbox on the same worktree, side by side;
/// each runs the restore, and two `npm install`s on one node_modules delete and rewrite the same directories under each other (ENOTEMPTY, then
/// ENOENT from the second one's tar). Different worktrees never wait for each other. Keyed by full path, case-insensitive on Windows.
public static class WorktreeLocks
{
    private static readonly Dictionary<string, SemaphoreSlim> Gates = new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    /// Held for the restore window only; dispose to release.
    public static async Task<IDisposable> EnterAsync(string worktree, CancellationToken ct)
    {
        var key = Path.TrimEndingDirectorySeparator(Path.GetFullPath(worktree));
        SemaphoreSlim gate;
        lock (Gates) { if (!Gates.TryGetValue(key, out gate!)) Gates[key] = gate = new SemaphoreSlim(1, 1); }
        await gate.WaitAsync(ct);
        return new Release(gate);
    }

    private sealed class Release(SemaphoreSlim gate) : IDisposable
    {
        private int _done;
        public void Dispose() { if (Interlocked.Exchange(ref _done, 1) == 0) gate.Release(); }
    }
}
