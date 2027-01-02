using System.Text.Json;
using Factory.Harness;
using Factory.Harness.Registry;

namespace Factory.S2;

/// `factory-s2 stop --pause`, as the run honours it: no new task starts, the ones running finish, and the run ends parked with the reason
/// "paused by you". The same run id resumes it like any parked run (stored plan kept, ledger replayed).
internal static class RunPause
{
    public static bool Requested(FactoryServices svc, string runId) => StopRequest.PauseRequested(svc.Settings.Workspace.RunDir(runId));

    /// How the park reads, and what `explain` quotes: the command that resumes.
    public static string Message(string resumeLine, string runId) =>
        resumeLine.StartsWith("re-run", StringComparison.Ordinal)
            ? $"paused by you, resume with the same run command and --run-id {runId}"
            : $"paused by you, resume with `{resumeLine}`";

    /// The phrase after "resume with" (what the run_paused row stores).
    public static string Resume(string resumeLine, string runId) =>
        resumeLine.StartsWith("re-run", StringComparison.Ordinal) ? $"the same run command and --run-id {runId}" : $"`{resumeLine}`";

    /// Writes the attempt's `run_paused` row (once: a second wave of the same attempt finds the first) and returns the park message.
    public static async Task<RunFinished> ParkAsync(FactoryServices svc, string runId, CancellationToken ct)
    {
        var started = new List<LedgerEvent>();
        var done = false;
        await foreach (var e in svc.Ledger.ReadAsync(runId, ct))
        {
            if (e.Kind == LedgerKinds.RunStarted) { started.Add(e); done = false; }
            else if (e.Kind == LedgerKinds.RunPaused) done = true;
        }
        var line = ResumeCommand.Line(started, runId);
        if (!done)
            await svc.LogAsync(runId, "run_control", LedgerKinds.RunPaused, outcome: "paused",
                payload: JsonSerializer.Serialize(new { resume = Resume(line, runId), next = Message(line, runId) }), ct: ct);
        return new RunFinished(runId, "parked", Message(line, runId));
    }
}
