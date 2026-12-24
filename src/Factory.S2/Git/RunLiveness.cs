namespace Factory.S2.Git;

/// Whether a run's process is still going. A running `factory-s2 run` holds `{runDir}/run.lock` open without sharing for as long as it lives;
/// the operating system drops the hold when the process ends however it ends (finished, Ctrl+C, killed, power cut), so a lock that
/// cannot be taken means the run is alive and one that can be taken means it is not. Used before a new run takes over a branch.
/// A run folder with no run.lock (made by an older Factory) reads as not alive.
public static class RunLiveness
{
    public const string LockFile = "run.lock";

    /// Marks the run alive until disposed. Null when the run is already held (a second process on the same run id): it is then guarded by the first.
    public static IDisposable? Hold(string runDir)
    {
        Directory.CreateDirectory(runDir);
        try { return new FileStream(Path.Combine(runDir, LockFile), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    public static bool IsAlive(string runDir)
    {
        var path = Path.Combine(runDir, LockFile);
        if (!File.Exists(path)) return false;
        try { using var _ = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None); return false; }
        catch (IOException) { return true; }
        catch (UnauthorizedAccessException) { return false; }
    }
}
