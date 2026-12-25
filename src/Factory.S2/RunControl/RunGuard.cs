using System.Collections.Concurrent;

namespace Factory.S2;

/// One run's cancellation, with a way to keep a stop away from the middle of a merge. Everything that cancels the run (Ctrl+C, a closed
/// terminal, SIGTERM, `factory-s2 stop`) goes through `Cancel`; code that must not be cut (a git merge into the integration branch, opening or
/// merging the pull request) holds `Critical` while it works. A cancel that arrives meanwhile is held and happens the moment the last
/// critical section ends. A second cancel while one is held is a force: it cancels at once.
public static class RunGuard
{
    private sealed class State
    {
        public readonly object Gate = new();
        public CancellationTokenSource? Cts;
        public int Critical;
        public string? Held;      // the reason of a cancel waiting for the critical sections to end
        public string? Reason;    // the reason the run was cancelled with
    }

    private static readonly ConcurrentDictionary<string, State> Runs = new();
    private static State Of(string runId) => Runs.GetOrAdd(runId, _ => new State());

    /// Starts guarding a run: `Cancel` will cancel this source.
    public static void Attach(string runId, CancellationTokenSource cts)
    {
        var s = Of(runId);
        lock (s.Gate) { s.Cts = cts; s.Held = null; s.Reason = null; }
    }

    /// Stops guarding. The reason stays readable, because the run's end is recorded after the run's body has finished.
    public static void Detach(string runId) { if (Runs.TryGetValue(runId, out var s)) lock (s.Gate) { s.Cts = null; s.Held = null; } }

    /// Why the run was cancelled (null: not cancelled through the guard).
    public static string? ReasonOf(string runId) => Runs.TryGetValue(runId, out var s) ? s.Reason : null;

    /// True when a cancel is waiting for a merge to finish.
    public static bool IsHeld(string runId) => Runs.TryGetValue(runId, out var s) && s.Held is not null;

    /// Cancels the run now, or when the running merge ends. Returns true when it cancelled now.
    public static bool Cancel(string runId, string reason, Action<string>? say = null)
    {
        var s = Of(runId);
        CancellationTokenSource? cts;
        lock (s.Gate)
        {
            if (s.Cts is null) return false;
            if (s.Critical > 0 && s.Held is null)
            {
                s.Held = reason;
                say?.Invoke("a merge is running: finishing it first so nothing is left half-merged, then stopping (Ctrl+C again in the run's own terminal forces it)");
                return false;
            }
            s.Reason ??= reason;
            s.Held = null;
            cts = s.Cts;
        }
        cts.Cancel();
        return true;
    }

    /// Marks work that must not be cut by a cancel until the returned handle is disposed.
    public static IDisposable Critical(string runId)
    {
        var s = Of(runId);
        lock (s.Gate) s.Critical++;
        return new Section(s);
    }

    private sealed class Section(State s) : IDisposable
    {
        private int _done;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _done, 1) == 1) return;
            CancellationTokenSource? cts = null;
            lock (s.Gate)
            {
                if (--s.Critical == 0 && s.Held is { } reason) { s.Reason ??= reason; s.Held = null; cts = s.Cts; }
            }
            cts?.Cancel();
        }
    }
}
