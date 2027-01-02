using System.Text.Json;
using System.Text.Json.Nodes;
using Factory.Core;

namespace Factory.Harness.Registry;

/// handover.yaml `events`: the derived events.json (designc.handover.events/1), every event on an in-scope arrow with its payload
/// resolved. Empty when the key is absent: an older handover behaves as before. A key that names a file that is not frozen, another
/// schema, a field that is not a type, ref, oneOf or object, a publisher or consumer that is not an element of elements.json, or an
/// event whose version is not the one on the elements.json interfaces is refused. Whether the payload can be generated (a type the
/// Factory has no form for, a value object with no definition) is the generator's to say, naming the field.
internal static class EventContractsReader
{
    public const string Schema = "designc.handover.events/1";

    public static List<EventContract> Read(Dictionary<string, object?> manifest, Dictionary<string, string> files, IEnumerable<string> elementIds, IReadOnlyList<ElementInterface> interfaces, List<string> errors)
    {
        if (manifest.GetValueOrDefault("events")?.ToString() is not { } path) return [];
        if (!files.TryGetValue(path, out var json)) { errors.Add($"handover.yaml: events '{path}' is not among the frozen files"); return []; }
        try
        {
            var root = JsonNode.Parse(json)!.AsObject();
            if (root["schema"]?.GetValue<string>() != Schema) { errors.Add($"{path}: schema is not {Schema}"); return []; }
            var parsed = EventContractsJson.read(root["events"]);
            if (parsed.IsError) { errors.Add($"{path}: {parsed.ErrorValue}"); return []; }
            var events = parsed.ResultValue.ToList();
            var before = errors.Count;
            Check(events, elementIds.ToHashSet(StringComparer.Ordinal), interfaces, path, errors);
            return errors.Count > before ? [] : events;
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or NullReferenceException) { errors.Add($"{path}: {e.Message}"); return []; }
    }

    private static void Check(List<EventContract> events, HashSet<string> ids, IReadOnlyList<ElementInterface> interfaces, string path, List<string> errors)
    {
        foreach (var e in events)
        {
            var where = $"{path}: {e.Pack}/{e.EventName}";
            foreach (var end in e.Publishers.Concat(e.Consumers).Where(x => !ids.Contains(x)).Distinct())
                errors.Add($"{where}: '{end}' is not an element of elements.json");
            if (e.Publishers.Length == 0 && e.Consumers.Length == 0) errors.Add($"{where}: has no publisher and no consumer");
            var mine = interfaces.Where(i => i.Kind == "event" && i.Id == $"{e.Pack}/{e.EventName}").ToList();
            if (mine.Count == 0) errors.Add($"{where}: elements.json has no interface for it");
            else if (mine.Any(i => i.Version != e.EventVersion)) errors.Add($"{where}: version {e.EventVersion} is not the version on the elements.json interfaces");
        }
        foreach (var dup in events.GroupBy(e => $"{e.Pack}/{e.EventName}").Where(g => g.Count() > 1))
            errors.Add($"{path}: {dup.Key} is listed twice");
    }
}
