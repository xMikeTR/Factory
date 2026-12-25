using System.Runtime.InteropServices;

namespace Factory.S2;

/// What a running `factory-s2 run` does for stop and pause: records its process (so a dead run can be told from a live one), takes over
/// Ctrl+C, SIGTERM and SIGHUP (a closed terminal) as a clean cancel, and polls for the request file `factory-s2 stop` leaves.
/// A cancel goes through RunGuard, which holds it back while a merge is running. A pause request is only read where a task would start
/// (StopRequest.PauseRequested), so the watcher prints it and goes on.
public sealed class RunControlHost : IDisposable
{
    /// How often the run looks for a request file. A sensible fixed value, not a setting.
    public static readonly TimeSpan DefaultPoll = TimeSpan.FromSeconds(1);

    private readonly string _runDir, _runId;
    private readonly bool _holdsRun;
    private readonly CancellationTokenSource _watchStop = new();
    private readonly Task _watcher;
    private readonly List<IDisposable> _signals = [];
    private readonly ConsoleCancelEventHandler? _ctrlC;
    private readonly Action<string> _say;

    private RunControlHost(string runDir, string runId, bool holdsRun, bool signals, TimeSpan poll, Action<string> say)
    {
        (_runDir, _runId, _say, _holdsRun) = (runDir, runId, say, holdsRun);
        if (signals)
        {
            var press = CtrlCPress(runId, say);
            _ctrlC = (_, e) => { e.Cancel = true; press(); };
            Console.CancelKeyPress += _ctrlC;
            foreach (var (sig, why) in new[] { (PosixSignal.SIGTERM, "the process was asked to stop (SIGTERM)"), (PosixSignal.SIGHUP, "the terminal was closed") })
            {
                try { _signals.Add(PosixSignalRegistration.Create(sig, c => { c.Cancel = true; RunGuard.Cancel(runId, why, say); })); }
                catch (Exception e) when (e is PlatformNotSupportedException or ArgumentException) { /* this OS has no such signal: the file request still works */ }
            }
        }
        _watcher = Task.Run(() => WatchAsync(poll, _watchStop.Token));
    }

    /// What one Ctrl+C does. The first asks for a cancel (held while a merge runs); the second is the only thing that forces one through a merge.
    public static Action CtrlCPress(string runId, Action<string> say)
    {
        var presses = 0;
        return () => RunGuard.Cancel(runId, "stopped with Ctrl+C", say, force: Interlocked.Increment(ref presses) > 1);
    }

    /// Begins controlling a run owned by this process. `holdsRun` is false when another process already holds the run: then this one leaves its files alone.
    public static RunControlHost Start(string runDir, string runId, CancellationTokenSource cts, bool holdsRun = true, bool signals = true, TimeSpan? poll = null, Action<string>? say = null)
    {
        RunGuard.Attach(runId, cts);
        if (holdsRun)
        {
            StopRequest.Clear(runDir); // a request left for an earlier attempt is not for this one
            RunProcessRecord.Write(runDir);
        }
        return new RunControlHost(runDir, runId, holdsRun, signals, poll ?? DefaultPoll, say ?? Console.WriteLine);
    }

    private async Task WatchAsync(TimeSpan poll, CancellationToken ct)
    {
        var told = false;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                switch (StopRequest.Read(_runDir))
                {
                    case StopRequest.Cancel:
                        _say("stop requested: cancelling the run");
                        RunGuard.Cancel(_runId, "cancelled by you (factory-s2 stop)", _say);
                        return;
                    case StopRequest.Pause when !told:
                        told = true;
                        _say("pause requested: no new task will start; the tasks running now will finish first");
                        break;
                }
                await Task.Delay(poll, ct);
            }
        }
        catch (OperationCanceledException) { }
    }

    public void Dispose()
    {
        _watchStop.Cancel();
        try { _watcher.Wait(TimeSpan.FromSeconds(2)); } catch (AggregateException) { }
        if (_ctrlC is not null) Console.CancelKeyPress -= _ctrlC;
        foreach (var s in _signals) s.Dispose();
        if (_holdsRun) StopRequest.Clear(_runDir);
        RunGuard.Detach(_runId);
        _watchStop.Dispose();
    }
}
