using System.Text;
using System.Text.Json;
using Factory.Core;
using Factory.Harness;

namespace Factory.S2;

/// What a change handover's units did in a run: the per-unit gate rows (ledger kind `unit_gate`) and the PR text built from them.
/// A handover without units (a one-item or design handover) has no unit rows and keeps its single-run PR title and body.
public static class UnitReport
{
    public const string Stage = "unit";

    /// One unit's gate at the end of its tasks: how many tasks, how many verify checks, and whether they all held.
    public sealed record UnitGate(string Unit, int Order, string Outcome, int Tasks, int Checks, string? Failure = null);

    /// The `unit_gate` payload.
    public static string Payload(HandoverUnit unit, IReadOnlyList<PlannedTask> tasks, string? failure = null) =>
        JsonSerializer.Serialize(new
        {
            unit = unit.Id, order = unit.Order, kind = unit.Kind, jira = unit.Jira?.Value,
            tasks = tasks.Select(t => t.Id.Value).ToArray(), checks = tasks.Sum(t => t.Verify.Length),
            failure = failure is null ? null : OneLine(failure),
        });

    /// A failure as one line of at most 160 characters, safe inside a table cell.
    public static string OneLine(string text)
    {
        var line = string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).Replace("|", "/");
        return line.Length <= 160 ? line : line[..157] + "...";
    }

    /// `[factory] change/<name>: N units` for a change; otherwise `[factory] <handover>: N tasks`.
    public static string Title(Handover handover, int taskCount) =>
        handover.Change is { } change
            ? $"[factory] {GitBranch(change.Value)}: {handover.Units.Length} unit{(handover.Units.Length == 1 ? "" : "s")}"
            : $"[factory] {handover.Id}: {taskCount} tasks";

    private static string GitBranch(string change) => Factory.S2.Git.GitWorkspace.ChangeBranch(change);

    /// The latest gate row per unit.
    public static IReadOnlyDictionary<string, UnitGate> Gates(IEnumerable<LedgerEvent> rows)
    {
        var gates = new Dictionary<string, UnitGate>();
        foreach (var e in rows.Where(e => e is { Kind: LedgerKinds.UnitGate, Outcome: not null, Payload: not null }))
        {
            try
            {
                using var doc = JsonDocument.Parse(e.Payload!);
                var r = doc.RootElement;
                var unit = r.GetProperty("unit").GetString()!;
                var failure = r.TryGetProperty("failure", out var f) && f.ValueKind == JsonValueKind.String ? f.GetString() : null;
                gates[unit] = new UnitGate(unit, r.GetProperty("order").GetInt32(), e.Outcome!, r.GetProperty("tasks").GetArrayLength(), r.GetProperty("checks").GetInt32(), failure);
            }
            catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException) { /* a row we did not write: ignore it */ }
        }
        return gates;
    }

    /// The per-unit table of the PR body: unit, Jira, gates, outcome; one row per unit in build order. Empty for a handover with no units.
    public static string Section(Handover handover, IReadOnlyDictionary<string, UnitGate> gates, IReadOnlySet<string>? dropped = null)
    {
        if (handover.Units.IsEmpty) return "";
        var sb = new StringBuilder();
        sb.AppendLine($"### Units ({handover.Units.Length}, built in order)");
        sb.AppendLine("| Unit | Jira | Gates | Outcome |").AppendLine("|---|---|---|---|");
        foreach (var u in Units.ordered(handover))
        {
            var jira = u.Jira is { } j ? j.Value : "-";
            if (dropped?.Contains(u.Id) == true)
                sb.AppendLine($"| {u.Id} | {jira} | - | dropped |");
            else if (gates.TryGetValue(u.Id, out var g))
                sb.AppendLine($"| {u.Id} | {jira} | {g.Checks} verify checks over {g.Tasks} task{(g.Tasks == 1 ? "" : "s")} | {(g.Failure is { Length: > 0 } why ? $"{g.Outcome}: {why}" : g.Outcome)} |");
            else
                sb.AppendLine($"| {u.Id} | {jira} | - | not built |");
        }
        return sb.ToString();
    }

    /// The units dropped so far: the `unit` of every `unit_dropped` row.
    public static IReadOnlySet<string> Dropped(IEnumerable<LedgerEvent> rows)
    {
        var dropped = new HashSet<string>();
        foreach (var e in rows.Where(e => e is { Kind: LedgerKinds.UnitDropped, Payload: not null }))
        {
            try
            {
                using var doc = JsonDocument.Parse(e.Payload!);
                if (doc.RootElement.TryGetProperty("unit", out var u) && u.GetString() is { } id) dropped.Add(id);
            }
            catch (JsonException) { /* a row we did not write: ignore it */ }
        }
        return dropped;
    }

    /// The PR body's unit table from the run ledger (gates, failures, drops); empty for a handover with no units.
    public static async Task<string> SectionAsync(ILedger ledger, string runId, Handover handover, CancellationToken ct)
    {
        if (handover.Units.IsEmpty) return "";
        var rows = new List<LedgerEvent>();
        await foreach (var e in ledger.ReadAsync(runId, ct)) if (e.Kind is LedgerKinds.UnitGate or LedgerKinds.UnitDropped) rows.Add(e);
        return Section(handover, Gates(rows), Dropped(rows));
    }

    private const string Heading = "### Units (";

    /// `body` with its unit table replaced by `section` (the table is appended when the body has none). Everything else is kept.
    public static string ReplaceSection(string body, string section)
    {
        var start = body.IndexOf(Heading, StringComparison.Ordinal);
        if (start < 0) return body.TrimEnd() + "\n\n" + section;
        var next = body.IndexOf("\n### ", start + Heading.Length, StringComparison.Ordinal);
        var tail = next < 0 ? "" : "\n" + body[(next + 1)..];
        return body[..start] + section.TrimEnd() + "\n" + tail;
    }
}
