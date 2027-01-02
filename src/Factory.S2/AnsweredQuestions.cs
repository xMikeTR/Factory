using System.Text;
using System.Text.Json;
using Factory.Harness;
using Factory.Harness.Registry;

namespace Factory.S2;

/// The pull request's list of the questions a person answered during this run (needs-decision ND-xxxx), so a reviewer sees what was asked and
/// what was chosen next to the design's own decisions. Only questions this run's ledger shows as resolved; the answer text is a person's, so it
/// is cut to one short line and its markdown is escaped.
public static class AnsweredQuestions
{
    private const int MaxItems = 20;
    private const int MaxQuestion = 160;
    private const int MaxNote = 240;

    public static async Task<string> SectionAsync(FactoryServices svc, string runId, CancellationToken ct)
    {
        var rows = new List<LedgerEvent>();
        await foreach (var e in svc.Ledger.ReadAsync(runId, ct))
            if (e.Kind == LedgerKinds.NeedsDecision) rows.Add(e);
        if (rows.Count == 0) return "";
        var registry = string.IsNullOrEmpty(svc.Settings.Workspace.RegistryPath)
            ? new Dictionary<string, NeedsDecisionResolution>()
            : (await new RegistryNeedsDecisions(svc.Settings.Workspace.RegistryPath).ResolutionsAsync(ct)).ToDictionary(kv => kv.Key, kv => kv.Value);
        return Section(rows, registry) is { } section ? "\n" + section : "";
    }

    private sealed record Raised(string? Id, List<Option>? Options);
    private sealed record Option(string? Id, string? Summary);
    private sealed record Resolved(string? Id, string? Question, string? Option, string? Note);
    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };

    /// The section for the run's needs-decision ledger rows (`raised`, `resolved`), or null when none was resolved.
    public static string? Section(IEnumerable<LedgerEvent> rows, IReadOnlyDictionary<string, NeedsDecisionResolution> registry)
    {
        var summaries = new Dictionary<string, string>(); // "<ND id>/<option id>" -> what that option said
        var resolved = new Dictionary<string, Resolved>(); // last resolution per ND id, in ledger order
        foreach (var e in rows)
        {
            if (e.Payload is null) continue;
            try
            {
                if (e.Outcome == "raised" && JsonSerializer.Deserialize<Raised>(e.Payload, Json) is { Id: { } rid } r)
                    foreach (var o in r.Options ?? []) if (o.Id is not null && o.Summary is not null) summaries[$"{rid}/{o.Id}"] = o.Summary;
                if (e.Outcome == "resolved" && JsonSerializer.Deserialize<Resolved>(e.Payload, Json) is { Id: { } id } x) resolved[id] = x;
            }
            catch (JsonException) { }
        }
        if (resolved.Count == 0) return null;

        var sb = new StringBuilder();
        sb.AppendLine("### Questions answered during the run");
        sb.AppendLine("Asked by the agents while building, answered by a person. Not part of the design's decisions above.");
        foreach (var (id, x) in resolved.Take(MaxItems))
        {
            var by = registry.TryGetValue(id, out var reg) ? reg.By : null;
            var chosen = x.Option is null ? "no option recorded"
                : summaries.TryGetValue($"{id}/{x.Option}", out var sum) ? $"{Text(x.Option, 40)}: {Text(sum, 120)}" : Text(x.Option, 40);
            sb.Append($"- {Text(id, 20)}: {Text(x.Question, MaxQuestion)} Answer: {chosen}.");
            if (!string.IsNullOrWhiteSpace(x.Note)) sb.Append($" Note: {Text(x.Note, MaxNote)}");
            if (!string.IsNullOrWhiteSpace(by)) sb.Append($" Answered by: {Text(by, 60)}.");
            sb.AppendLine();
        }
        if (resolved.Count > MaxItems) sb.AppendLine($"- ... and {resolved.Count - MaxItems} more (see the run ledger).");
        return sb.ToString();
    }

    /// One line, cut to `max`, with markdown and mentions made inert: it is a person's or an agent's text, not ours.
    internal static string Text(string? s, int max)
    {
        var line = string.Join(' ', (s ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (line.Length > max) line = line[..max].TrimEnd() + "...";
        var sb = new StringBuilder();
        foreach (var c in line)
        {
            if ("\\`*_[]<>|#!&".Contains(c)) sb.Append('\\');
            sb.Append(c);
            if (c == '@') sb.Append('\u200b');
        }
        return sb.ToString();
    }
}
