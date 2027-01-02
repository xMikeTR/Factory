using Factory.Harness;

namespace Factory.S2;

/// `factory-s2 stop <run-id> [--pause] [--repo <dir>]`: asks a running run to stop, or records the end of one whose process is gone.
/// It never kills or signals a process. A live run is asked with a request file in its run folder (`StopRequest`); the run reads it
/// within a second. A dead run is ended in the ledger as `cancelled`. When it cannot tell which, it says so and does nothing.
public static class StopCommand
{
    /// The run id (the first word that is not `--pause` or an option's value) and whether `--pause` was given. `--pause` takes no value.
    public static (string? RunId, bool Pause) Parse(string[] args, IReadOnlyDictionary<string, string> opts)
    {
        string? id = null; var pause = false;
        for (var i = 0; i < args.Length; i++)
        {
            if (args[i] == "--pause") { pause = true; continue; }
            if (args[i].StartsWith("--")) { if (i + 1 < args.Length && !args[i + 1].StartsWith("--")) i++; continue; }
            id ??= args[i];
        }
        return (id ?? opts.GetValueOrDefault("run-id"), pause);
    }

    public static async Task<int> RunAsync(string[] args, IReadOnlyDictionary<string, string> opts, TextWriter output, TextWriter error, CancellationToken ct,
        Func<string, RunPresence>? presence = null)
    {
        var (runId, pause) = Parse(args, opts);
        if (runId is null) { error.WriteLine("usage: factory-s2 stop <run-id> [--pause] [--repo <dir>]"); return 2; }
        var settings = FactorySettings.FromEnvironment(opts.GetValueOrDefault("repo") ?? ".", opts.GetValueOrDefault("registry"), opts.GetValueOrDefault("base"));
        var runDir = settings.Workspace.RunDir(runId);
        var rows = new List<LedgerEvent>();
        using var ledger = new JsonlLedger(Path.Combine(settings.Workspace.StateDir, "ledger.jsonl"));
        await foreach (var e in ledger.ReadAsync(runId, ct)) rows.Add(e);
        if (!rows.Any(r => r.Kind == LedgerKinds.RunStarted))
        {
            error.WriteLine($"No run with id {runId} in {settings.Workspace.StateDir} (is --repo the code repo the run used?).");
            return 1;
        }
        var last = rows.FindLastIndex(r => r.Kind == LedgerKinds.RunStarted);
        if (rows.Skip(last).FirstOrDefault(RunExplainer.IsEnd) is { } end)
        {
            output.WriteLine($"Run {runId} already ended ({end.Outcome ?? "ended"}). Nothing to stop.");
            return 0;
        }

        switch ((presence ?? (d => RunProcessRecord.Check(runDirOf(d))))(runDir))
        {
            case RunPresence.Alive:
                StopRequest.Write(runDir, pause ? StopRequest.Pause : StopRequest.Cancel);
                output.WriteLine(pause
                    ? $"Asked run {runId} to pause. It will stop after the current task."
                    : $"Asked run {runId} to cancel. It will stop now (a merge in progress is finished first).");
                return 0;
            case RunPresence.Gone:
                var reason = "the run's process was gone (recorded by factory-s2 stop)";
                try { using var progress = ServiceWiring.ProgressLedger(settings); await Factory.Harness.Registry.RunAttempt.EndAsync(progress, runId, "cancelled", reason, ct); }
                catch (Exception e) when (e is IOException or System.Text.Json.JsonException or UnauthorizedAccessException)
                {   // the registry could not be told (no stored handover yet): the run's own ledger still gets the end
                    await Factory.Harness.Registry.RunAttempt.EndAsync(ledger, runId, "cancelled", reason, ct);
                }
                RunOutcomeFile.Write(runDir, runId, "cancelled", reason, null);
                output.WriteLine($"Run {runId} is not running any more. Recorded it as cancelled.");
                return 0;
            default:
                error.WriteLine($"Cannot tell whether run {runId} is still running (it may be on another machine). Nothing was changed.");
                return 1;
        }

        static string runDirOf(string d) => d;
    }
}
