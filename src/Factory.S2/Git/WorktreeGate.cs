using Factory.Harness;
using System.Collections.Concurrent;

namespace Factory.S2.Git;

/// One worktree add / remove / prune (and the branch deletes that look at which branches are checked out) at a time per repository.
/// `git worktree add` writes its entry in `.git/worktrees/<name>/` file by file, and every git command that lists the entries (an add, a prune,
/// `branch -D`) reads them all: a second add that starts while the first is mid-write fails with
/// "fatal: failed to read .git/worktrees/<name>/commondir: Success" and takes the run with it.
///
/// The key is the repository's git common dir, not a GitWorkspace instance, so the workspace, the preview and replay runners and the registry
/// checkout all share one gate when they touch one repository. Inside a process it is a semaphore; across processes it is an exclusive lock file
/// in the common dir (`factory-worktree.lock`, held open without sharing; the OS drops it if the process dies). Not reentrant: nothing that holds
/// it takes another lock or calls back into it, and it is never held together with the merge lock.
public static class WorktreeGate
{
    private static readonly ConcurrentDictionary<string, string> CommonDirs = new();
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> InProcess = new();
    private static readonly TimeSpan GiveUp = TimeSpan.FromMinutes(5);
    public const string LockFile = "factory-worktree.lock";

    public static async Task<IAsyncDisposable> EnterAsync(string repoPath, CancellationToken ct)
    {
        var key = await CommonDirAsync(repoPath, ct);
        var gate = InProcess.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try { return new Held(gate, await TakeFileAsync(key, ct)); }
        catch { gate.Release(); throw; }
    }

    private static async Task<string> CommonDirAsync(string repoPath, CancellationToken ct)
    {
        var full = Path.GetFullPath(repoPath);
        if (CommonDirs.TryGetValue(full, out var known)) return known;
        var r = await ProcessRunner.RunAsync("git", ["-c", "core.hooksPath=/dev/null", "-c", "core.fsmonitor=false", "rev-parse", "--path-format=absolute", "--git-common-dir"], full, TimeSpan.FromMinutes(1), ct: ct);
        // Not a repository (git will say so itself when the command runs): the path stands in as the key.
        var key = r.Succeeded && r.Output.Trim() is { Length: > 0 } dir ? Path.GetFullPath(dir) : full;
        return CommonDirs[full] = OperatingSystem.IsWindows() ? key.ToLowerInvariant() : key;
    }

    private static async Task<FileStream?> TakeFileAsync(string commonDir, CancellationToken ct)
    {
        if (!Directory.Exists(commonDir)) return null;
        var path = Path.Combine(commonDir, LockFile);
        var until = DateTime.UtcNow + GiveUp;
        while (true)
        {
            try { return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException) when (DateTime.UtcNow < until) { await Task.Delay(40, ct); }
            catch (UnauthorizedAccessException) { return null; } // a read-only repository: the in-process gate still holds
        }
    }

    private sealed class Held(SemaphoreSlim gate, FileStream? file) : IAsyncDisposable
    {
        private int _done;

        public ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _done, 1) == 1) return ValueTask.CompletedTask;
            file?.Dispose();
            gate.Release();
            return ValueTask.CompletedTask;
        }
    }
}
