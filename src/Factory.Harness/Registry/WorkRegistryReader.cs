using System.Text.Json;
using Factory.Core;
using Microsoft.FSharp.Collections;
using Microsoft.FSharp.Core;
using YamlDotNet.Serialization;

namespace Factory.Harness.Registry;

/// The registry's work items and the ledger facts that decide where each one stands. Problems are
/// plain sentences (designc's Work.validate wording); an item with a problem is left out of Items.
public sealed record WorkRegistry(
    IReadOnlyList<WorkItem> Items,
    IReadOnlyList<string> Problems,
    IReadOnlyList<(long Ts, LedgerFact Fact)> Facts,
    IReadOnlyList<string> ParityScenarios,
    IReadOnlyList<FeatureFile> Features);

/// Reads designc's `work/<id>.yaml` (format owned by Designc, not forked here) through
/// `WorkItem.create`, and the `ledger/*.jsonl` rows the work digest cares about.
public static class WorkRegistryReader
{
    private static readonly IDeserializer Yaml = new DeserializerBuilder().Build();

    public static async Task<WorkRegistry> ReadAsync(string registryPath, CancellationToken ct)
    {
        var problems = new List<string>();
        var requirements = await RequirementsAsync(registryPath, problems, ct);
        var drafts = new List<WorkDraft>();
        var dir = Path.Combine(registryPath, "work");
        if (Directory.Exists(dir))
            foreach (var file in Directory.GetFiles(dir, "*.yaml").OrderBy(f => f, StringComparer.Ordinal))
            {
                try
                {
                    var map = Yaml.Deserialize<Dictionary<string, object?>>(await File.ReadAllTextAsync(file, ct)) ?? [];
                    drafts.Add(Draft(map));
                }
                catch (Exception e) when (e is YamlDotNet.Core.YamlException or InvalidCastException)
                {
                    problems.Add($"{Path.GetFileName(file)}: not a readable work item ({e.Message})");
                }
            }

        var features = await FeaturesAsync(registryPath, problems, ct);
        var featureIds = features.Select(f => f.Id).ToHashSet();
        var ids = drafts.Select(d => d.Id).ToHashSet();
        var items = new List<WorkItem>();
        foreach (var d in drafts)
        {
            var (item, own) = Check(d, requirements, ids, featureIds);
            if (item is null) problems.AddRange(own); else items.Add(item);
        }
        // One ticket per work item: a later item holding a key an earlier one holds is left out, with the problem named.
        var dupes = WorkItemModule.duplicateJira(ListModule.OfSeq(items)).ToList();
        problems.AddRange(dupes.Select(x => x.Item2));
        items.RemoveAll(i => dupes.Any(x => x.Item1.Equals(i.Id)));
        return new WorkRegistry(items, problems, await FactsAsync(registryPath, ct), await ParityScenariosAsync(registryPath, problems, ct), features);
    }

    /// The item when nothing is wrong with it, else the problems (requirement, elements, dependencies, then WorkItem.create's own).
    private static (WorkItem? Item, List<string> Problems) Check(WorkDraft d, Dictionary<string, HashSet<string>> requirements, HashSet<string> ids, HashSet<string> featureIds)
    {
        var own = new List<string>();
        if (d.Requirement is { } rq && !string.IsNullOrWhiteSpace(rq.Value))
        {
            if (!requirements.TryGetValue(rq.Value, out var elements)) own.Add($"{d.Id}: requirement {rq.Value} does not exist in requirements/.");
            else own.AddRange(d.Elements.Where(e => !elements.Contains(e)).Select(e =>
                $"{d.Id}: {e} is not an element of requirement {rq.Value}. Add it to the requirement, or take it out of this item."));
        }
        if (d.Requirement is { } rf && !string.IsNullOrWhiteSpace(rf.Value))
            own.AddRange(d.DoneWhen.Select((e, i) => (e, n: i + 1)).Where(x => x.e.Item1 == "feature" && !string.IsNullOrWhiteSpace(x.e.Item2) && !featureIds.Contains(x.e.Item2.Trim()))
                .Select(x => $"{d.Id}: done_when entry {x.n} names feature {x.e.Item2.Trim()}, which is not in features/."));
        own.AddRange(d.DependsOn.Where(x => !ids.Contains(x)).Select(x => $"{d.Id}: depends_on {x} is not a work item."));
        var made = WorkItemModule.create(d);
        if (made.IsError) own.AddRange(made.ErrorValue.Select(e => WorkErrorModule.describe(d.Id, e)));
        return own.Count > 0 ? (null, own) : (made.ResultValue, own);
    }

    /// The ids of `parity/scenarios/*.yaml` (designc's format; only the id is read here), what "parity: all" means.
    private static async Task<IReadOnlyList<string>> ParityScenariosAsync(string registryPath, List<string> problems, CancellationToken ct)
    {
        var ids = new List<string>();
        var dir = Path.Combine(registryPath, "parity", "scenarios");
        if (!Directory.Exists(dir)) return ids;
        foreach (var file in Directory.GetFiles(dir, "*.yaml").OrderBy(f => f, StringComparer.Ordinal))
        {
            try
            {
                var m = Yaml.Deserialize<Dictionary<string, object?>>(await File.ReadAllTextAsync(file, ct)) ?? [];
                if (m.GetValueOrDefault("id")?.ToString() is { Length: > 0 } id) ids.Add(id);
                else problems.Add($"parity/scenarios/{Path.GetFileName(file)}: has no id; parity: all leaves it out.");
            }
            catch (Exception e) when (e is YamlDotNet.Core.YamlException or InvalidCastException)
            {
                problems.Add($"parity/scenarios/{Path.GetFileName(file)}: not readable ({e.Message}); parity: all leaves it out.");
            }
        }
        return ids;
    }

    /// `features/*.yaml` and `*.yml` (designc's feature map): only what the runner needs. A file that cannot be read is a problem, not a crash;
    /// designc owns the rules about what a feature file must say.
    private static async Task<IReadOnlyList<FeatureFile>> FeaturesAsync(string registryPath, List<string> problems, CancellationToken ct)
    {
        var found = new List<FeatureFile>();
        var dir = Path.Combine(registryPath, "features");
        if (!Directory.Exists(dir)) return found;
        var files = Directory.GetFiles(dir, "*.yaml").Concat(Directory.GetFiles(dir, "*.yml")).OrderBy(f => f, StringComparer.Ordinal);
        foreach (var file in files)
        {
            var name = Path.GetFileName(file);
            var id = Path.GetFileNameWithoutExtension(file);
            try
            {
                var m = Yaml.Deserialize<Dictionary<string, object?>>(await File.ReadAllTextAsync(file, ct)) ?? [];
                if (m.GetValueOrDefault("id")?.ToString() is { Length: > 0 } own && own != id)
                    problems.Add($"features/{name}: id {own} is not the file name; done_when and the runner use the file name.");
                var journeys = Items(m.GetValueOrDefault("journeys")).Select(j => Journey(j)).ToList();
                var entries = Items(m.GetValueOrDefault("entry_points")).Select(e => e.GetValueOrDefault("id")?.ToString() ?? "").Where(x => x.Length > 0).ToList();
                found.Add(new FeatureFile(id, $"features/{name}", journeys, entries));
            }
            catch (Exception e) when (e is YamlDotNet.Core.YamlException or InvalidCastException or ArgumentException)
            {
                problems.Add($"features/{name}: not readable ({e.Message}); done_when: feature and the runner leave it out.");
            }
        }
        return found;
    }

    private static IEnumerable<Dictionary<object, object?>> Items(object? v) =>
        v is IEnumerable<object> xs ? xs.OfType<IDictionary<object, object>>().Select(d => d.ToDictionary(kv => kv.Key, kv => (object?)kv.Value)) : [];

    private static object? Get(IDictionary<object, object?> m, string key) => m.TryGetValue(key, out var v) ? v : null;

    private static FeatureJourney Journey(Dictionary<object, object?> j)
    {
        var steps = Get(j, "steps") is IEnumerable<object> xs ? xs.ToList() : [];
        var marker = steps.Any(s => s is string t && t == "entry");
        FeatureEffect? effect = null;
        if (Get(j, "proves") is IDictionary<object, object?> proves && Get(proves, "effect") is IDictionary<object, object?> eff
            && Get(eff, "api") is IDictionary<object, object?> api)
        {
            int? status = null;
            JsonElement? shape = null;
            if (Get(eff, "expect") is IDictionary<object, object?> expect)
            {
                if (int.TryParse(Get(expect, "status")?.ToString(), out var st)) status = st;
                if (Get(expect, "shape") is { } sh) shape = JsonSerializer.SerializeToElement(Plain(sh));
            }
            effect = new FeatureEffect(Get(api, "method")?.ToString() ?? "", Get(api, "path")?.ToString() ?? "", status, shape);
        }
        return new FeatureJourney(Get(j, "id")?.ToString() ?? "", steps.Count, marker, effect);
    }

    /// YAML's untyped maps and lists as something System.Text.Json can write (keys become strings).
    private static object? Plain(object? v) => v switch
    {
        IDictionary<object, object?> d => d.ToDictionary(kv => kv.Key.ToString() ?? "", kv => Plain(kv.Value)),
        IEnumerable<object> xs when v is not string => xs.Select(Plain).ToList(),
        _ => v,
    };

    private static async Task<Dictionary<string, HashSet<string>>> RequirementsAsync(string registryPath, List<string> problems, CancellationToken ct)
    {
        var map = new Dictionary<string, HashSet<string>>();
        var dir = Path.Combine(registryPath, "requirements");
        if (!Directory.Exists(dir)) return map;
        foreach (var file in Directory.GetFiles(dir, "*.yaml"))
        {
            try
            {
                var m = Yaml.Deserialize<Dictionary<string, object?>>(await File.ReadAllTextAsync(file, ct)) ?? [];
                if (m.GetValueOrDefault("id")?.ToString() is { Length: > 0 } id) map[id] = Strings(m.GetValueOrDefault("elements")).ToHashSet();
            }
            catch (YamlDotNet.Core.YamlException e) { problems.Add($"requirements/{Path.GetFileName(file)}: not readable ({e.Message}); work items naming it will say it does not exist."); }
        }
        return map;
    }

    private static WorkDraft Draft(Dictionary<string, object?> m)
    {
        FSharpOption<string> Opt(string key) => m.GetValueOrDefault(key)?.ToString() is { } s ? FSharpOption<string>.Some(s) : FSharpOption<string>.None;

        FSharpOption<Tuple<string, string>> target = FSharpOption<Tuple<string, string>>.None;
        if (m.GetValueOrDefault("target") is IDictionary<object, object> t && t.Count > 0)
        {
            var kv = t.First();
            target = FSharpOption<Tuple<string, string>>.Some(Tuple.Create(kv.Key.ToString() ?? "", kv.Value?.ToString() ?? ""));
        }

        var doneWhen = new List<Tuple<string, string>>();
        if (m.GetValueOrDefault("done_when") is IEnumerable<object> entries)
            foreach (var e in entries.OfType<IDictionary<object, object>>())
            {
                // An entry with several (or no) kinds is passed on as "?" so WorkItem.create reports it by position.
                var kv = e.Count == 1 ? e.First() : default;
                doneWhen.Add(Tuple.Create(e.Count == 1 ? kv.Key.ToString() ?? "" : "?", e.Count == 1 ? kv.Value?.ToString() ?? "" : ""));
            }

        return new WorkDraft(
            m.GetValueOrDefault("id")?.ToString() ?? "",
            Opt("requirement"),
            ListModule.OfSeq(Strings(m.GetValueOrDefault("elements"))),
            Opt("repo"),
            target,
            ListModule.OfSeq(Strings(m.GetValueOrDefault("depends_on"))),
            ListModule.OfSeq(Strings(m.GetValueOrDefault("writes"))),
            ListModule.OfSeq(doneWhen),
            Opt("jira"));
    }

    private static IEnumerable<string> Strings(object? v) =>
        v is IEnumerable<object> xs ? xs.Select(x => x?.ToString() ?? "") : [];

    private static async Task<IReadOnlyList<(long, LedgerFact)>> FactsAsync(string registryPath, CancellationToken ct)
    {
        var facts = new List<(long, LedgerFact)>();
        var dir = Path.Combine(registryPath, "ledger");
        if (!Directory.Exists(dir)) return facts;
        foreach (var file in Directory.GetFiles(dir, "*.jsonl").OrderBy(f => f, StringComparer.Ordinal))
            foreach (var line in await File.ReadAllLinesAsync(file, ct))
                if (Fact(line) is { } f) facts.Add(f);
        return facts.OrderBy(f => f.Item1).ToList();
    }

    private static List<string> TextList(JsonElement r, string name) =>
        r.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Array
            ? v.EnumerateArray().Select(x => x.ValueKind == JsonValueKind.String ? x.GetString()! : x.ToString()).ToList()
            : [];

    private static FSharpOption<long> OptLong(JsonElement r, string name) =>
        r.TryGetProperty(name, out var v) && v.TryGetInt64(out var n) ? FSharpOption<long>.Some(n) : FSharpOption<long>.None;

    internal static (long, LedgerFact)? Fact(string line)
    {
        if (string.IsNullOrWhiteSpace(line)) return null;
        try
        {
            using var doc = JsonDocument.Parse(line);
            var r = doc.RootElement;
            if (r.ValueKind != JsonValueKind.Object) return null;
            string? S(string n) => r.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
            FSharpOption<string> O(string n) => S(n) is { } s ? FSharpOption<string>.Some(s) : FSharpOption<string>.None;
            var ts = r.TryGetProperty("ts", out var t) && t.ValueKind == JsonValueKind.Number ? t.GetInt64() : 0L;
            LedgerFact? fact = S("kind") switch
            {
                "needs_decision" when S("status") == "open" && S("id") is { } id =>
                    LedgerFact.NewNeedsDecisionOpened(id, O("task"), O("element"), S("question") ?? ""),
                "needs_decision" or "needs_decision_resolved" when S("id") is { } id && (S("status") ?? "resolved") == "resolved" =>
                    LedgerFact.NewNeedsDecisionResolved(id),
                "item_awaiting_human" when S("item") is { } i => LedgerFact.NewItemAwaitingHuman(i, O("reason")),
                "item_pulled" when S("item") is { } i => LedgerFact.NewItemPulled(i),
                "item_gate" when S("item") is { } i && S("gate") is { } g =>
                    LedgerFact.NewItemGate(i, g, S("outcome") == "pass", O("commit"),
                        !r.TryGetProperty("dirty", out var dirty) || dirty.ValueKind != JsonValueKind.False),
                "item_done" when S("item") is { } i =>
                    LedgerFact.NewItemDone(i, O("commit"),
                        ListModule.OfSeq(TextList(r, "evidence"))),
                "ui_acceptance_failed" when S("task") is { } k && S("ac") is { } ac =>
                    LedgerFact.NewAcceptanceFailed(k, ac, S("element") ?? "", S("commit") ?? ""),
                "item_conflict_deferred" when S("item") is { } i => LedgerFact.NewConflictDeferred(i, O("reason")),
                "item_recheck" when S("item") is { } i =>
                    LedgerFact.NewItemRecheck(i, r.TryGetProperty("stale", out var st) && st.ValueKind == JsonValueKind.True,
                        ListModule.OfSeq(TextList(r, "reasons"))),
                "handover" when S("item") is { } i && S("handover") is { } h => LedgerFact.NewItemFrozen(i, h, S("revision") ?? ""),
                "item_budget" when S("item") is { } i && S("status") is { } bs =>
                    LedgerFact.NewItemBudgetReading(i, bs,
                        OptLong(r, "limit_tokens"), OptLong(r, "spent_tokens"),
                        O("reason")),
                "escape" when S("id") is { } e => LedgerFact.NewEscapeRecorded(e, O("origin")),
                "parity_result" when S("scenario") is { } sc && S("commit") is { } pc && ParityOutcomeModule.parse(S("outcome") ?? "") is { } po =>
                    LedgerFact.NewParityResult(sc, pc, po.Value),
                "feature_result" when S("feature") is { } ft && S("commit") is { } fc && ParityOutcomeModule.parse(S("outcome") ?? "") is { } fo =>
                    LedgerFact.NewFeatureResult(ft, fc, fo.Value),
                "wip_limit_changed" when r.TryGetProperty("limit", out var l) && l.TryGetInt32(out var n) => LedgerFact.NewWipLimitChanged(n),
                _ => null,
            };
            return fact is null ? null : (ts, fact);
        }
        catch (JsonException) { return null; }
    }
}
