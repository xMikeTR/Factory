using Factory.Core;

namespace Factory.S2;

/// The typed API client is generated only from `calls` operation interfaces (the operation set on a designc arrow). A design with screens whose arrow
/// to the API names no operation gets no client, and the agents write one by hand. This says so before the build, as a warning: a design whose API
/// is not known yet must still build.
public static class UiClientCheck
{
    public const string NoClient = "API_CLIENT_NOT_GENERATED";

    private const string Fix = "In designc: set the operation on the arrow from the screen's element to the API (it comes from the OpenAPI file under contracts/openapi), then freeze again.";

    public static List<CheckIssue> Advisories(Handover handover)
    {
        var issues = new List<CheckIssue>();
        if (handover.Ui.IsEmpty) return issues;

        var calls = handover.Interfaces.Where(i => i.Role == "calls" && i.Kind == "operation" && i.Method is not null && i.Path is not null)
            .Select(i => (Method: i.Method.Value.ToUpperInvariant(), Path: i.Path.Value)).ToHashSet();

        // (a) operations the scenarios use that no generated client covers
        var uncovered = new SortedDictionary<string, SortedSet<string>>(StringComparer.Ordinal);
        foreach (var t in handover.ScenarioTests)
            foreach (var s in t.Scenarios.Where(s => s.Operation != null))
            {
                var method = s.Operation.Value.Item2.ToUpperInvariant();
                var path = s.Operation.Value.Item3;
                if (calls.Contains((method, path))) continue;
                var key = method + " " + path;
                if (!uncovered.TryGetValue(key, out var screens)) uncovered[key] = screens = new SortedSet<string>(StringComparer.Ordinal);
                screens.Add(t.Screen);
            }
        foreach (var (op, screens) in uncovered)
            issues.Add(new CheckIssue(NoClient, null, null,
                $"operation {op} (used by screen {string.Join(", ", screens.Select(s => $"'{s}'"))}) is on no arrow in the design, so no API client will be generated for it and the agents will write that code by hand",
                Fix));
        if (issues.Count > 0) return issues;

        // (b) an arrow from an element that owns a screen, with nothing on it
        var screenOwners = handover.Elements.Where(e => handover.Ui.Any(u => Owns(e, u.File))).Select(e => e.Id.Value).ToHashSet();
        var wired = handover.Interfaces.Select(i => (i.From, i.To)).ToHashSet();
        var bare = handover.Relationships.Select(r => (From: r.From.Value, To: r.To.Value))
            .Where(r => screenOwners.Contains(r.From) && !screenOwners.Contains(r.To) && !wired.Contains((r.From, r.To)))
            .Distinct().OrderBy(r => r.From, StringComparer.Ordinal).ThenBy(r => r.To, StringComparer.Ordinal);
        foreach (var (from, to) in bare)
            issues.Add(new CheckIssue(NoClient, from, null,
                $"the arrow from '{from}' to '{to}' names no operation, so no API client will be generated for it and the agents will write that code by hand",
                Fix));
        return issues;
    }

    private static bool Owns(ElementSpec element, string file) => element.CodeAreas.Any(a => PathPatternModule.matches(a, file));
}
