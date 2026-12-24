using System.Text.Json;
using Factory.Core;
using Microsoft.FSharp.Collections;
using YamlDotNet.Serialization;

namespace Factory.S2;

/// How a screen's generated tests reach a state through a write (UiRoutes), read from the handover. A control that stages a write but supplies nothing
/// to write cannot make an honest page send a request. Where the handover has another route that does, the tests take it and the check says so (a
/// warning); where it has none and the declared operation needs data in its body, no page can pass, and the check refuses before any model call.
public static class UiRouteCheck
{
    public const string NoData = "UI_WRITE_HAS_NO_DATA";
    public const string Dataless = "UI_CONTROL_STAGES_NO_DATA";

    /// The route context of one screen: its spec's states and the scenarios of the page and the overlays it hosts. Empty without scenarios.
    public static RouteCtx Ctx(Handover handover, UiScreen screen) =>
        UiRoutes.ctxOf(screen.Spec.Text, handover.ScenarioTests, ListModule.OfSeq(new[] { screen.Screen }.Concat(screen.Overlays)));

    /// The screens that get a page-level path test (a screen with a machine and paths that is not itself an overlay), with their findings.
    public static List<(UiScreen Screen, RouteFinding Finding, RouteCtx Ctx)> Findings(Handover handover)
    {
        var overlays = UiOverlay.names(handover.Ui);
        var rows = new List<(UiScreen, RouteFinding, RouteCtx)>();
        foreach (var screen in handover.Ui)
        {
            if (overlays.Contains(screen.Screen) || screen.Paths.IsEmpty || screen.Machine is null) continue;
            var ctx = Ctx(handover, screen);
            foreach (var f in UiRoutes.findings(ctx, screen.Paths)) rows.Add((screen, f, ctx));
        }
        return rows;
    }

    /// The fields the body of each non-GET operation the screen's scenarios declare must carry, by `METHOD path`. An operation the contracts do not
    /// describe, or whose body has no required field, is left out: nothing says it needs data.
    public static Dictionary<string, List<string>> RequiredBodies(Handover handover, UiScreen screen)
    {
        var names = new HashSet<string>(screen.Overlays) { screen.Screen };
        var wanted = handover.ScenarioTests.Where(t => names.Contains(t.Screen)).SelectMany(t => t.Scenarios).Where(s => s.Operation != null)
            .Select(s => (Method: s.Operation.Value.Item2.ToLowerInvariant(), Path: s.Operation.Value.Item3)).Where(o => o.Method != "get").Distinct().ToList();
        var found = new Dictionary<string, List<string>>();
        if (wanted.Count == 0) return found;
        foreach (var text in handover.ApiContractTexts)
        {
            object? root;
            try { root = new DeserializerBuilder().Build().Deserialize<object>(text.Text); }
            catch (YamlDotNet.Core.YamlException) { continue; }
            foreach (var (method, path) in wanted)
            {
                var op = Get(Get(Get(root, "paths"), path), method);
                var schema = Get(Get(Get(Get(op, "requestBody"), "content"), "application/json"), "schema");
                var required = Required(root, schema, 0);
                if (required.Count > 0) found[method.ToUpperInvariant() + " " + path] = required;
            }
        }
        return found;
    }

    private static object? Get(object? node, string key) =>
        node is IDictionary<object, object> d && d.TryGetValue(key, out var v) ? v : null;

    private static List<string> Required(object? root, object? schema, int depth)
    {
        if (schema is null || depth > 4) return [];
        if (Get(schema, "$ref") is string r && r.StartsWith("#/"))
        {
            var node = root;
            foreach (var part in r[2..].Split('/')) node = Get(node, part);
            return Required(root, node, depth + 1);
        }
        var names = new List<string>();
        if (Get(schema, "required") is IEnumerable<object> req) names.AddRange(req.OfType<string>());
        if (Get(schema, "allOf") is IEnumerable<object> all) foreach (var part in all) names.AddRange(Required(root, part, depth + 1));
        return names.Distinct().ToList();
    }

    private static string Control(RouteFinding f) => $"'{f.Name}' ({f.Role})";
    private static string StatesText(IEnumerable<string> states) => string.Join(", ", states.Select(s => $"'{s}'"));

    /// Errors: a state needs a write, the declared operation's body has required fields, and no route supplies them.
    public static List<CheckIssue> Errors(Handover handover)
    {
        var issues = new List<CheckIssue>();
        foreach (var (screen, f, _) in Findings(handover))
        {
            if (f.Alternative is not null || f.Faults.IsEmpty) continue;
            var needs = RequiredBodies(handover, screen);
            if (needs.Count == 0) continue;
            var body = string.Join("; ", needs.Select(n => $"{n.Key} needs {string.Join(", ", n.Value)} in its body"));
            issues.Add(new CheckIssue(NoData, screen.Screen, null,
                $"screen '{screen.Screen}': control {Control(f)} stages a write but fills in or chooses nothing to send, and no other way through the design does, so state {StatesText(f.Faults)} can only be reached by a write with no data ({body}). No honest page can pass the tests the Factory writes for it",
                $"In designc: give {Control(f)} a field to fill or select before it stages (or an approved test scenario that clicks it with the data to send), then freeze again."));
        }
        return issues;
    }

    /// Warnings: a control that stages a write with no data. The tests use another route when there is one, and stop before the write when there is none.
    public static List<CheckIssue> Advisories(Handover handover)
    {
        var issues = new List<CheckIssue>();
        foreach (var (screen, f, _) in Findings(handover))
        {
            var refused = f.Alternative is null && !f.Faults.IsEmpty && RequiredBodies(handover, screen).Count > 0;
            if (refused) continue;
            var message = f.Alternative is { Value: var alt }
                ? $"screen '{screen.Screen}': control {Control(f)} stages a write but fills in or chooses nothing to send. The generated tests reach the write through {alt} instead ({f.Paths.Length} path line(s) rerouted){(!f.Faults.IsEmpty ? $", including state {StatesText(f.Faults)}" : "")}; nothing is left uncovered, but the design does not say what '{f.Name}' stages"
                : $"screen '{screen.Screen}': control {Control(f)} stages a write but fills in or chooses nothing to send, and no other way through the design does. {f.Paths.Length} path line(s) stop before the write{(!f.Faults.IsEmpty ? $", and state {StatesText(f.Faults)} is not reached" : "")}: the page cannot send a request for them";
            issues.Add(new CheckIssue(Dataless, screen.Screen, null, message,
                $"In designc: give {Control(f)} a field to fill or select before it stages (or an approved test scenario that clicks it with the data to send), then freeze again."));
        }
        return issues;
    }

    /// The `ui_route_note` ledger payload: the advisories, plainly, one per control. Null when there are none.
    public static string? NotesPayload(Handover handover)
    {
        var notes = Advisories(handover).Select(a => a.Message).ToArray();
        return notes.Length == 0 ? null : JsonSerializer.Serialize(new { notes });
    }

    /// The notes a `ui_route_note` row carries (empty for none).
    public static List<string> NotesOf(IEnumerable<Factory.Harness.LedgerEvent> rows)
    {
        var row = rows.FirstOrDefault(r => r.Kind == Factory.Harness.LedgerKinds.UiRouteNote && r.Payload is not null);
        if (row is null) return [];
        using var doc = JsonDocument.Parse(row.Payload!);
        return doc.RootElement.TryGetProperty("notes", out var n) ? n.EnumerateArray().Select(x => x.GetString()).OfType<string>().ToList() : [];
    }
}
