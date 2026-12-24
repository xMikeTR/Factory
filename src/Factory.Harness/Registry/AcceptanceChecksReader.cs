using System.Text.Json;
using Factory.Core;
using Microsoft.FSharp.Collections;
using Microsoft.FSharp.Core;

namespace Factory.Harness.Registry;

using Core = Factory.Core.Core;

/// handover.yaml `acceptance_checks` (designc docs/acceptance-checks.md): the frozen file that says which cases of each UI criterion have an
/// assertion of their own (schema `designc.handover.acceptance-checks/1`). No key is None: older handovers do not record it, which is unknown, not zero.
/// A key that names a file that is not frozen, is not JSON or has another shape is an error, never "unknown".
internal static class AcceptanceChecksReader
{
    public const string Schema = "designc.handover.acceptance-checks/1";

    public static FSharpOption<FSharpList<AcceptanceCheckCriterion>> Read(Dictionary<string, object?> manifest, Dictionary<string, string> files, List<string> errors)
    {
        var none = FSharpOption<FSharpList<AcceptanceCheckCriterion>>.None;
        if (!manifest.TryGetValue("acceptance_checks", out var raw)) return none;
        if (raw is not string { Length: > 0 } path) { errors.Add("handover.yaml: acceptance_checks must name a frozen file"); return none; }
        if (!files.TryGetValue(path, out var json)) { errors.Add($"handover.yaml: acceptance_checks '{path}' is not among the frozen files"); return none; }
        var before = errors.Count;
        var criteria = new List<AcceptanceCheckCriterion>();
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("schema", out var schema) || schema.GetString() != Schema)
                errors.Add($"{path}: schema must be '{Schema}'");
            else if (!root.TryGetProperty("criteria", out var list) || list.ValueKind != JsonValueKind.Array)
                errors.Add($"{path}: criteria must be a list");
            else
                foreach (var c in list.EnumerateArray())
                {
                    var id = Text(c, "criterion"); var spec = Text(c, "spec");
                    if (id is null || spec is null || !c.TryGetProperty("cases", out var cases) || cases.ValueKind != JsonValueKind.Array)
                    { errors.Add($"{path}: each criterion needs criterion, spec and cases"); continue; }
                    var parsed = new List<AcceptanceCheckCase>();
                    foreach (var k in cases.EnumerateArray())
                    {
                        if (Text(k, "state") is not { } state || Text(k, "test") is not { } test
                            || !k.TryGetProperty("index", out var i) || !i.TryGetInt32(out var index)
                            || !k.TryGetProperty("assertions", out var a) || !a.TryGetInt32(out var assertions) || assertions < 0)
                        { errors.Add($"{path}: {id} has a case without index, state, test and assertions"); continue; }
                        parsed.Add(new AcceptanceCheckCase(index, state, test, assertions));
                    }
                    criteria.Add(new AcceptanceCheckCriterion(id, spec, Core.ToList(parsed)));
                }
        }
        catch (JsonException e) { errors.Add($"{path}: not valid JSON ({e.Message})"); }
        return errors.Count > before ? none : FSharpOption<FSharpList<AcceptanceCheckCriterion>>.Some(Core.ToList(criteria));
    }

    private static string? Text(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String && p.GetString() is { Length: > 0 } s ? s : null;
}
