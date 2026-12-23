using System.Text.Json;
using Factory.Harness;
using Factory.Harness.Registry;

namespace Factory.S2;

/// The model account's usage limit ended an attempt. The run parks (exit 3, projected as parked), no unit gate or design checkpoint is written, no task
/// is blamed, and the message says when the limit resets, that nothing is lost, and the command that goes on.
public static class UsageLimitStop
{
    public static string Message(string? resets, string resume) =>
        $"{ModelUsageLimitException.Describe(resets)}. Next: after the limit resets, {(resume.StartsWith("re-run", StringComparison.Ordinal) ? resume : "run `" + resume + "`")}";

    /// Writes the `usage_limit` row (the run ledger's own, so `explain` can say it) and returns the message the run ends with.
    public static async Task<string> LogAsync(FactoryServices svc, string runId, string? resets, CancellationToken ct)
    {
        var rows = new List<LedgerEvent>();
        await foreach (var e in svc.Ledger.ReadAsync(runId, ct)) if (e.Kind == LedgerKinds.RunStarted) rows.Add(e);
        var message = Message(resets, ResumeCommand.Line(rows, runId));
        await svc.LogAsync(runId, "usage_limit", LedgerKinds.UsageLimit, outcome: "stopped",
            payload: JsonSerializer.Serialize(new { resets, next = message }), ct: ct);
        return message;
    }
}
