using System.Text;
using System.Text.Json;
using Factory.Core;

namespace Factory.Harness.Registry;

/// Where the frozen code maps of a run's references live (`Folder`, mirroring the handover's own layout) and which references the handover says have one.
public sealed record ReferenceMapSource(string Folder, IReadOnlyList<Reference> References)
{
    public bool Any => References.Any(r => r.Map is not null);
}

/// Code maps of read-only references (designc >= 1cb376c, handover.yaml `references[].map`): frozen evidence of the legacy structure,
/// never the design. Reading is confined to the map file the handover names; nothing here writes.
public static class ReferenceMaps
{
    /// The map text of `key`, or an error line starting ERROR/DENIED. Only a key the handover lists with a map is served, and only from inside `Folder`.
    public static bool TryRead(ReferenceMapSource? source, string key, out string text)
    {
        text = "";
        if (source is null || !source.Any) { text = "ERROR: this run has no reference maps"; return false; }
        var reference = source.References.FirstOrDefault(r => r.Key == key);
        if (reference is null)
        {
            text = $"ERROR: no reference '{key}'; the keys with a map are {string.Join(", ", MappedKeys(source))}";
            return false;
        }
        if (reference.Map is null)
        {
            text = $"ERROR: reference '{key}' has no map; the keys with a map are {string.Join(", ", MappedKeys(source))}";
            return false;
        }
        var root = Path.GetFullPath(source.Folder).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var rel = reference.Map.Value;
        var full = Path.GetFullPath(Path.Combine(root, rel));
        var realRoot = ScopedWorkspace.RealPath(root.TrimEnd(Path.DirectorySeparatorChar)).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var inside = !Path.IsPathRooted(rel)
                     && (full + Path.DirectorySeparatorChar).StartsWith(root, StringComparison.Ordinal)
                     && (ScopedWorkspace.RealPath(full) + Path.DirectorySeparatorChar).StartsWith(realRoot, StringComparison.Ordinal);
        if (!inside) { text = $"DENIED: the map of reference '{key}' is outside the handover"; return false; }
        if (!File.Exists(full)) { text = $"ERROR: the map of reference '{key}' is not available in this run"; return false; }
        text = File.ReadAllText(full);
        return true;
    }

    private static IEnumerable<string> MappedKeys(ReferenceMapSource s) => s.References.Where(r => r.Map is not null).Select(r => r.Key).Order(StringComparer.Ordinal);

    /// The "Reference maps" brief section, or null when no reference has a map (so every other brief stays byte-identical).
    /// Counts come from parsing the frozen file; a file that is missing or does not parse is "map unreadable", with no counts.
    public static string? BriefSection(ReferenceMapSource? source)
    {
        if (source is null || !source.Any) return null;
        var sb = new StringBuilder();
        sb.AppendLine("## Reference maps");
        sb.AppendLine("These references have a frozen code map, extracted by designc: evidence of the legacy structure, not the design. " +
                      "Read one with `get_reference_map` (key); it returns the map as JSON (elements, dependencies, endpoints). " +
                      "The reference's own files are still read through `read_reference` and `list_reference` (the `--reference key=path` binding).");
        foreach (var r in source.References.Where(r => r.Map is not null))
            sb.AppendLine($"- `{r.Key}` ({r.Kind}): {Counts(source, r.Key)}");
        return sb.ToString();
    }

    private static string Counts(ReferenceMapSource source, string key)
    {
        if (!TryRead(source, key, out var text)) return "map unreadable";
        try
        {
            using var doc = JsonDocument.Parse(text);
            var root = doc.RootElement;
            return $"{Count(root, "elements")} elements, {Count(root, "endpoints")} endpoints";
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException) { return "map unreadable"; }
    }

    private static int Count(JsonElement root, string name) =>
        root.ValueKind == JsonValueKind.Object && root.TryGetProperty(name, out var a) && a.ValueKind == JsonValueKind.Array ? a.GetArrayLength() : throw new InvalidOperationException(name);
}
