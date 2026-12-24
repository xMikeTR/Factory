using System.Text.Json;
using Factory.Harness;
using Factory.Harness.Registry;

namespace Factory.S2;

/// A finished, passing build whose merge needs a person's typed answer, with nobody to ask (no terminal). It is not a failure:
/// the run parks (exit 3) with an `awaiting_merge` row on the Merge ledger kind that names the integration commit, and says what to do.
/// A resume that finds the same commit goes straight to the merge question instead of verifying everything again.
internal static class MergeWait
{
    public const string Outcome = "awaiting_merge";

    public static async Task<RunFinished> ParkAsync(FactoryServices svc, string runId, CancellationToken ct)
    {
        var rows = await ReadAsync(svc, runId, ct);
        var url = rows.LastOrDefault(r => r is { Kind: LedgerKinds.Merge, Payload: not null } && Url(r.Payload!) is not null) is { } tier ? Url(tier.Payload!) : null;
        var head = await svc.Git.HeadAsync(svc.Git.IntegrationPath(runId), ct);
        await svc.LogAsync(runId, "merge", LedgerKinds.Merge, outcome: Outcome, payload: JsonSerializer.Serialize(new { url, head }), ct: ct);
        return new RunFinished(runId, "parked", Message(url, ResumeCommand.Line(rows, runId)));
    }

    public static string Message(string? url, string command) =>
        $"awaiting_merge{(url is null ? "" : " " + url)}: the build is finished and every check passed; nothing failed. A person must approve the merge, and this run has no terminal to ask on. " +
        $"Nothing was merged. To answer, run this where you can type: {command}. It goes straight to the merge question; nothing is built again.";

    /// True when the last merge outcome of the run is `awaiting_merge` and the integration branch is still at the commit that was verified.
    public static async Task<bool> StillWaitingAsync(FactoryServices svc, string runId, CancellationToken ct)
    {
        if (svc.IsSplit) return false;
        var rows = await ReadAsync(svc, runId, ct);
        var last = rows.LastOrDefault(r => r is { Kind: LedgerKinds.Merge, Outcome: Outcome or "merged" or "not_merged" });
        if (last is not { Outcome: Outcome, Payload: { } p } || HeadOf(p) is not { } head) return false;
        return string.Equals(head, await svc.Git.HeadAsync(svc.Git.IntegrationPath(runId), ct), StringComparison.OrdinalIgnoreCase);
    }

    private static async Task<List<LedgerEvent>> ReadAsync(FactoryServices svc, string runId, CancellationToken ct)
    {
        var rows = new List<LedgerEvent>();
        await foreach (var e in svc.Ledger.ReadAsync(runId, ct)) rows.Add(e);
        return rows;
    }

    private static string? Url(string payload) => Field(payload, "url");
    private static string? HeadOf(string payload) => Field(payload, "head");

    private static string? Field(string payload, string name)
    {
        try
        {
            using var doc = JsonDocument.Parse(payload);
            return doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        }
        catch (JsonException) { return null; }
    }
}
