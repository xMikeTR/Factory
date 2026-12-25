using System.Diagnostics;
using System.Text.Json;
using Factory.S2.Git;

namespace Factory.S2;

public enum RunPresence { Alive, Gone, Unknown }

/// `.factory/runs/<id>/process.json`: which process runs this attempt, written when the run starts.
///
///     {"pid": 1234, "started": "<UTC start time of that process>", "host": "<machine name>"}
///
/// `factory-s2 stop` uses it to tell a run whose process is gone (killed, power loss) from one that is still working. A pid alone is not
/// enough, because the OS reuses pids: the same pid with a different start time is another process, so the run is gone.
/// Nothing here ever signals or kills a process.
public static class RunProcessRecord
{
    public const string FileName = "process.json";
    private static readonly TimeSpan Tolerance = TimeSpan.FromSeconds(2);

    public static string PathIn(string runDir) => Path.Combine(runDir, FileName);

    public static void Write(string runDir)
    {
        Directory.CreateDirectory(runDir);
        using var me = Process.GetCurrentProcess();
        var tmp = PathIn(runDir) + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(new { pid = me.Id, started = me.StartTime.ToUniversalTime(), host = Environment.MachineName }) + "\n");
        File.Move(tmp, PathIn(runDir), overwrite: true);
    }

    /// Whether the process that runs (or ran) this run is there. `Unknown` when the evidence does not settle it; the caller then does nothing.
    public static RunPresence Check(string runDir) => Check(runDir, ProcessStart);

    /// `startOf` answers a pid's start time (null: no such process). Injected so a test needs no real second process.
    public static RunPresence Check(string runDir, Func<int, DateTimeOffset?> startOf)
    {
        // The run holds an OS lock on its run.lock while it lives (released by the OS when the process dies, however it dies).
        if (RunLiveness.IsAlive(runDir)) return RunPresence.Alive;
        var record = Read(runDir);
        if (record is null)
            return File.Exists(Path.Combine(runDir, RunLiveness.LockFile)) ? RunPresence.Gone : RunPresence.Unknown; // a run from before this record: its lock is free
        var (pid, started, host) = record.Value;
        if (!string.Equals(host, Environment.MachineName, StringComparison.OrdinalIgnoreCase)) return RunPresence.Unknown; // another machine: cannot look
        var now = startOf(pid);
        if (now is null) return RunPresence.Gone;
        return (now.Value - started).Duration() <= Tolerance ? RunPresence.Alive : RunPresence.Gone;
    }

    private static (int Pid, DateTimeOffset Started, string Host)? Read(string runDir)
    {
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(PathIn(runDir)));
            var r = doc.RootElement;
            return (r.GetProperty("pid").GetInt32(), r.GetProperty("started").GetDateTimeOffset(), r.GetProperty("host").GetString() ?? "");
        }
        catch (Exception e) when (e is IOException or JsonException or KeyNotFoundException or InvalidOperationException or FormatException or UnauthorizedAccessException) { return null; }
    }

    private static DateTimeOffset? ProcessStart(int pid)
    {
        try { using var p = Process.GetProcessById(pid); return p.StartTime.ToUniversalTime(); }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception) { return null; }
    }
}
