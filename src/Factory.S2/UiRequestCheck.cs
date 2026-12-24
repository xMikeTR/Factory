using System.Text.Json;
using System.Text.RegularExpressions;
using Factory.Core;
using Microsoft.FSharp.Collections;
using Microsoft.FSharp.Core;

namespace Factory.S2;

/// F9: reads the request log the generated page test wrote (`.factory/requests/<screen>/<state>.json`) and the legacy baseline's
/// requests (registry `parity/baselines/<scenario>/legacy.json`, scenarios whose `screen:` is this one), and asks `RequestParity`.
public static class UiRequestCheck
{
    /// null when the page tests wrote no log for the screen (nothing can be judged).
    /// `declared` are requests the approved handover names for this screen outside its spec's data sources (see `Declared`); they make a
    /// request listed and are never owed a call.
    public static RequestFindings? Check(string integration, string screen, string specText, string? registry, IEnumerable<string>? declared = null)
    {
        var dir = Path.Combine(integration, ".factory", "requests", screen);
        if (!Directory.Exists(dir)) return null;
        var logs = new List<LoggedRequest>();
        foreach (var file in Directory.EnumerateFiles(dir, "*.json").OrderBy(f => f, StringComparer.Ordinal))
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(file));
            foreach (var e in doc.RootElement.EnumerateArray())
            {
                var body = e.TryGetProperty("body", out var b) && b.ValueKind == JsonValueKind.String ? FSharpOption<string>.Some(b.GetString()!) : FSharpOption<string>.None;
                logs.Add(new LoggedRequest(e.GetProperty("method").GetString()!, e.GetProperty("path").GetString()!, e.GetProperty("matched").GetBoolean(), JsonShapes.ofBody(body)));
            }
        }
        var sources = Sources(specText);
        return RequestParity.compareWith(ListModule.OfSeq(declared ?? []), ListModule.OfSeq(logs), ListModule.OfSeq(sources), Legacy(registry, screen));
    }

    /// The `source` of each data entry of a screen spec (`GET /api/x`).
    public static List<string> Sources(string specText)
    {
        var sources = new List<string>();
        using var spec = JsonDocument.Parse(specText);
        if (spec.RootElement.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object)
            foreach (var d in data.EnumerateObject())
                if (d.Value.ValueKind == JsonValueKind.Object && d.Value.TryGetProperty("source", out var s) && s.ValueKind == JsonValueKind.String) sources.Add(s.GetString()!);
        return sources;
    }

    /// What the approved design declares for a page outside its own spec's data sources, read from the handover (its frozen, sha-checked
    /// copy), never from the checkout an agent can edit: the operation (`METHOD path`) of each scenario of the page, and the same for the
    /// overlays it hosts, plus the data sources of those overlays (a popup built inside its host is fetched by the host page).
    public static List<string> Declared(Handover handover, UiScreen page)
    {
        var names = new HashSet<string>(page.Overlays) { page.Screen };
        var declared = new List<string>();
        foreach (var t in handover.ScenarioTests.Where(t => names.Contains(t.Screen)))
            foreach (var c in t.Scenarios.Where(c => c.Operation != null)) declared.Add(c.Operation.Value.Item2.ToUpperInvariant() + " " + c.Operation.Value.Item3);
        foreach (var o in handover.Ui.Where(u => page.Overlays.Contains(u.Screen)))
            declared.AddRange(Sources(o.Spec.Text));
        return declared.Distinct().ToList();
    }

    private static FSharpOption<FSharpList<LegacyRequest>> Legacy(string? registry, string screen)
    {
        if (registry is null) return FSharpOption<FSharpList<LegacyRequest>>.None;
        var scenarios = Path.Combine(registry, "parity", "scenarios");
        if (!Directory.Exists(scenarios)) return FSharpOption<FSharpList<LegacyRequest>>.None;
        var rows = new List<LegacyRequest>();
        var any = false;
        foreach (var y in Directory.EnumerateFiles(scenarios, "*.yaml"))
        {
            if (!Regex.IsMatch(File.ReadAllText(y), @"^screen:\s*['""]?" + Regex.Escape(screen) + @"['""]?\s*$", RegexOptions.Multiline)) continue;
            var legacy = Path.Combine(registry, "parity", "baselines", Path.GetFileNameWithoutExtension(y), "legacy.json");
            if (!File.Exists(legacy)) continue;
            using var doc = JsonDocument.Parse(File.ReadAllText(legacy));
            if (!doc.RootElement.TryGetProperty("requests", out var reqs) || reqs.ValueKind != JsonValueKind.Array) continue; // not recorded
            any = true;
            foreach (var r in reqs.EnumerateArray())
            {
                var shape = r.TryGetProperty("request", out var q) && q.ValueKind != JsonValueKind.Null ? FSharpOption<JsonShape>.Some(JsonShapes.ofShapeElement(q)) : FSharpOption<JsonShape>.None;
                rows.Add(new LegacyRequest(r.GetProperty("method").GetString()!, r.GetProperty("path").GetString()!, shape));
            }
        }
        return any ? FSharpOption<FSharpList<LegacyRequest>>.Some(ListModule.OfSeq(rows)) : FSharpOption<FSharpList<LegacyRequest>>.None;
    }
}
