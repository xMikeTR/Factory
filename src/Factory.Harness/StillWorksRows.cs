using System.Text.Json;

namespace Factory.Harness;

/// What the acceptance baseline row says, as text: the lines `explain` and the PR show. Reads only the `compared` / `unknown` row the
/// integration verify wrote; the baseline run's own row (`recorded`) carries the per-test results and says nothing to a person.
public static class StillWorksRows
{
    /// The lines of the last comparison, or none.
    public static IReadOnlyList<string> Lines(IEnumerable<LedgerEvent> rows)
    {
        var last = rows.LastOrDefault(r => r.Kind == LedgerKinds.AcceptanceBaseline && r.Outcome is "compared" or "unknown" && LinesOf(r).Count > 0);
        return last is null ? [] : LinesOf(last);
    }

    public static IReadOnlyList<string> LinesOf(LedgerEvent r)
    {
        if (r.Payload is null) return [];
        try
        {
            using var doc = JsonDocument.Parse(r.Payload);
            return doc.RootElement.TryGetProperty("lines", out var l) && l.ValueKind == JsonValueKind.Array
                ? l.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!).ToList()
                : [];
        }
        catch (JsonException) { return []; }
    }

    /// The PR text, or null when there is nothing to say.
    public static string? Section(IEnumerable<LedgerEvent> rows) =>
        Lines(rows) is { Count: > 0 } lines ? "### Acceptance tests\n" + string.Concat(lines.Select(l => $"- {l}\n")) : null;
}
