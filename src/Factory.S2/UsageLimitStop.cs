using System.Text.Json;
using Factory.Harness;
using Factory.Harness.Registry;

namespace Factory.S2;

/// The model account's usage limit ended an attempt. The run parks (exit 3, projected as parked), no unit gate or design checkpoint is written, no task
/// is blamed, and the message says when the limit resets, that nothing is lost, and the command that goes on.
public static class UsageLimitStop
{
    /// `alsoInWave` says what else happened in the cut-off wave (a team that failed, a task that needs a decision), so the stop does not hide it.
    public static string Message(string? resets, string resume, string? alsoInWave = null) =>
        $"{ModelUsageLimitException.Describe(resets)}.{(string.IsNullOrEmpty(alsoInWave) ? "" : " Also in this wave: " + alsoInWave + ".")} Next: after the limit resets, {(resume.StartsWith("re-run", StringComparison.Ordinal) ? resume : "run `" + resume + "`")}";

    /// Writes the `usage_limit` row (the run ledger's own, so `explain` can say it) and returns the message the run ends with.
    /// One row per attempt: when this attempt already wrote one (the wave did, then the exit path saw the same stop), that one stands.
    public static async Task<string> LogAsync(ILedger ledger, string runId, string? resets, CancellationToken ct, string? alsoInWave = null)
    {
        var started = new List<LedgerEvent>();
        string? already = null;
        await foreach (var e in ledger.ReadAsync(runId, ct))
        {
            if (e.Kind == LedgerKinds.RunStarted) { started.Add(e); already = null; }
            else if (e.Kind == LedgerKinds.UsageLimit && e.Payload is { } p) already = JsonDocument.Parse(p).RootElement.GetProperty("next").GetString();
        }
        if (already is not null) return already;
        var message = Message(resets, ResumeCommand.Line(started, runId), alsoInWave);
        await ledger.AppendAsync(new LedgerEvent(runId, "S2", "usage_limit", LedgerKinds.UsageLimit, Outcome: "stopped",
            Payload: JsonSerializer.Serialize(new { resets, next = message })), ct);
        return message;
    }
}
