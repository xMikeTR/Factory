using System.Globalization;
using YamlDotNet.Serialization;

namespace Factory.Harness.Registry;

/// A frozen handover is a snapshot; designc freezes a new one each time the item is frozen again, and they pile up in
/// `<registry>/handovers/`. A run on an older one builds against a design that has since changed, so a new run refuses it
/// when a newer frozen handover of the same item exists. The item is `work_item` (one-item freeze) or `change` (change
/// freeze) in handover.yaml; "newer" is the manifest's `created` time (the id's yyyymmdd prefix when `created` is unreadable).
public static class StaleHandover
{
    public const string Flag = "allow-stale-handover";

    private sealed record Info(string Id, string? Item, DateTimeOffset? Created, string Day);

    /// The newer handover's id, or null when this is the newest of its item, names no item, or is not under a registry folder.
    public static string? NewerThan(string handoverDir, string? registryPath)
    {
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(handoverDir));
        var mine = Read(full);
        if (mine?.Item is null) return null;
        var root = registryPath is { Length: > 0 } ? Path.Combine(Path.GetFullPath(registryPath), "handovers") : Path.GetDirectoryName(full);
        if (root is null || !Directory.Exists(root)) return null;
        string? newest = null;
        Info? best = null;
        foreach (var dir in Directory.EnumerateDirectories(root).Order(StringComparer.Ordinal))
        {
            if (string.Equals(Path.GetFullPath(dir), full, StringComparison.Ordinal)) continue;
            var other = Read(dir);
            if (other?.Item != mine.Item || !IsNewer(other, mine)) continue;
            if (best is null || IsNewer(other, best)) { best = other; newest = other.Id; }
        }
        return newest;
    }

    /// The newest frozen handover directory under `<registry>/handovers/` (by `created`, else the id's day), or null when there is none.
    public static string? Newest(string registryPath)
    {
        var root = Path.Combine(Path.GetFullPath(registryPath), "handovers");
        if (!Directory.Exists(root)) return null;
        string? newest = null;
        Info? best = null;
        foreach (var dir in Directory.EnumerateDirectories(root).Order(StringComparer.Ordinal))
        {
            var info = Read(dir);
            if (info is null) continue;
            if (best is null || !IsNewer(best, info)) { best = info; newest = dir; } // a tie goes to the later name
        }
        return newest;
    }

    public static string Message(string newerId, string item) =>
        $"a newer handover {newerId} exists for {item}; run that one, or pass --{Flag}";

    public static string? ItemOf(string handoverDir) => Read(Path.TrimEndingDirectorySeparator(Path.GetFullPath(handoverDir)))?.Item;

    private static bool IsNewer(Info a, Info b) =>
        a.Created is { } x && b.Created is { } y ? x > y : string.CompareOrdinal(a.Day, b.Day) > 0;

    private static Info? Read(string dir)
    {
        try
        {
            var file = Path.Combine(dir, "handover.yaml");
            if (!File.Exists(file)) return null;
            var m = new DeserializerBuilder().Build().Deserialize<Dictionary<string, object?>>(File.ReadAllText(file)) ?? [];
            string? S(string k) => m.TryGetValue(k, out var v) && v?.ToString() is { Length: > 0 } s ? s : null;
            var id = S("id") ?? Path.GetFileName(dir);
            var item = S("work_item") ?? (S("change") is { } c ? $"change {c}" : null);
            DateTimeOffset? created = DateTimeOffset.TryParse(S("created"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var t) ? t : null;
            return new Info(id, item, created, id.Split('-')[0]);
        }
        catch (Exception e) when (e is YamlDotNet.Core.YamlException or IOException or UnauthorizedAccessException) { return null; }
    }
}
