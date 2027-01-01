using System.Text.Json;
using System.Text.Json.Nodes;
using Factory.Core;

namespace Factory.Harness.Registry;

using Core = Factory.Core.Core;

/// handover.yaml `relationships`: the derived relationships.json (designc.handover.relationships/1), what the design decided on each
/// drawn arrow (retry, timeout, delivery, ...). Empty when the key is absent: an older handover behaves as before. A key that names a file
/// that is not frozen, another schema, an end that is not an element of elements.json (any element, code-backed or not: a call to an
/// external system is the point), an entry with no properties, or a value that is not a string, number, boolean or list is refused.
/// A `d.*` name this Factory does not know is carried unchanged: designc's metamodel decides which properties travel, not the Factory.
internal static class RelationshipDesignsReader
{
    public const string Schema = "designc.handover.relationships/1";

    public static List<RelationshipDesign> Read(Dictionary<string, object?> manifest, Dictionary<string, string> files, IEnumerable<string> elementIds, List<string> errors)
    {
        var result = new List<RelationshipDesign>();
        if (manifest.GetValueOrDefault("relationships")?.ToString() is not { } path) return result;
        if (!files.TryGetValue(path, out var json)) { errors.Add($"handover.yaml: relationships '{path}' is not among the frozen files"); return result; }
        var before = errors.Count;
        var ids = elementIds.ToHashSet(StringComparer.Ordinal);
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.GetProperty("schema").GetString() != Schema) { errors.Add($"{path}: schema is not {Schema}"); return []; }
            var index = 0;
            foreach (var entry in root.GetProperty("relationships").EnumerateArray())
            {
                var from = entry.GetProperty("from").GetString()!;
                var to = entry.GetProperty("to").GetString()!;
                var label = entry.TryGetProperty("label", out var l) && l.ValueKind == JsonValueKind.String ? l.GetString()! : "";
                var where = $"relationships.json: [{index++}] '{from}' -> '{to}'";
                foreach (var end in new[] { from, to }.Where(e => !ids.Contains(e)).Distinct())
                    errors.Add($"{where}: '{end}' is not an element of elements.json");
                var props = new List<Tuple<string, string>>();
                var declared = entry.TryGetProperty("properties", out var p) && p.ValueKind == JsonValueKind.Object && p.EnumerateObject().Any();
                if (!declared) { errors.Add($"{where}: has no properties (designc writes only arrows that declare one)"); continue; }
                foreach (var prop in p.EnumerateObject())
                {
                    if (!prop.Name.StartsWith("d.", StringComparison.Ordinal)) { errors.Add($"{where}: '{prop.Name}' is not a d.* property"); continue; }
                    if (prop.Value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined or JsonValueKind.Object)
                    { errors.Add($"{where}: {prop.Name} must be a string, number, boolean or list"); continue; }
                    // Compact JSON text, so the value round-trips as designc wrote it: "backoff", 3, ["Quote"].
                    props.Add(Tuple.Create(prop.Name, JsonNode.Parse(prop.Value.GetRawText())!.ToJsonString()));
                }
                result.Add(new RelationshipDesign(from, to, label, Core.ToList(props)));
            }
        }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException) { errors.Add($"{path}: {e.Message}"); return []; }
        return errors.Count > before ? [] : result;
    }
}
