using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Factory.Core;
using Microsoft.FSharp.Core;
using YamlDotNet.Serialization;

namespace Factory.Harness.Registry;

using Core = Factory.Core.Core; // "Core" alone binds to the namespace Factory.Core from inside Factory.*

/// A handover frozen by Designc (handovers/&lt;id&gt;/): handover.yaml names elements.json and the bound
/// decisions and lists every file with its hash16. elements.json is Designc's resolved model (its
/// docs/handover-elements.schema.json), so the DSL is never parsed here; only elements that declare
/// code are code-backed and appear in the Handover.
public sealed partial class DesigncHandoverReader : IHandoverSource
{
    public async Task<Handover> LoadAsync(string handoverDir, S2Config config, CancellationToken ct)
    {
        var errors = new List<string>();
        var manifestPath = Path.Combine(handoverDir, "handover.yaml");
        if (!File.Exists(manifestPath)) Reject(handoverDir, ["handover.yaml is missing"]);

        var manifestBytes = await File.ReadAllBytesAsync(manifestPath, ct);
        Dictionary<string, object?> manifest;
        try { manifest = Yaml.Deserialize<Dictionary<string, object?>>(Encoding.UTF8.GetString(manifestBytes)) ?? []; }
        catch (YamlDotNet.Core.YamlException e) { Reject(handoverDir, [$"handover.yaml is not readable: {e.Message}"]); return null!; }

        var id = Str(manifest, "id");
        if (id is null) errors.Add("handover.yaml: id is required");

        // Integrity: every frozen file must still hash to what Designc recorded.
        var files = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var entry in List(manifest, "files").OfType<Dictionary<object, object?>>())
        {
            var rel = entry.GetValueOrDefault("path") as string;
            var hash = entry.GetValueOrDefault("hash")?.ToString();
            if (rel is null || hash is null) { errors.Add("handover.yaml: every file needs path and hash"); continue; }
            var full = Path.Combine(handoverDir, rel);
            if (!File.Exists(full)) { errors.Add($"{rel} is listed in handover.yaml but missing"); continue; }
            var text = await File.ReadAllTextAsync(full, ct);
            if (Hash16(text) != hash) errors.Add($"{rel} does not match its frozen hash (changed after the handover was frozen)");
            files[rel] = text;
        }

        var apiContracts = ApiContracts(manifest, files, errors);
        var elementsPath = Str(manifest, "elements");
        var resolved = elementsPath is null
            ? Fail("handover.yaml names no elements file; re-freeze it with a designc that writes elements.json")
            : files.TryGetValue(elementsPath, out var json) ? ParseElements(json, apiContracts, errors)
            : Fail($"handover.yaml: elements '{elementsPath}' is not among the frozen files");

        var elements = resolved is null ? [] : Elements(resolved.Value, errors);
        var byName = resolved?.Elements.GroupBy(e => e.Name).ToDictionary(g => g.Key, g => g.First().Id) ?? [];

        var decisions = new List<BoundDecision>();
        foreach (var did in List(manifest, "decisions").Select(d => d?.ToString()).OfType<string>())
        {
            var rel = files.Keys.FirstOrDefault(k => Regex.IsMatch(k, $@"^decisions/{Regex.Escape(did)}\.ya?ml$"));
            if (rel is null) { errors.Add($"decision {did} is listed but its file is not frozen"); continue; }
            decisions.Add(Decision(did, Yaml.Deserialize<Dictionary<string, object?>>(files[rel]) ?? [], byName, errors));
        }

        var vocabulary = resolved?.Events ?? [];

        var protectedPaths = Patterns(config.ProtectedPaths, "S2Config.ProtectedPaths", errors)
            .Concat(Patterns(resolved?.Reserved ?? [], "elements.json reserved", errors))
            .DistinctBy(p => p.Value).ToList();
        protectedPaths = Core.WithBuiltInProtected(protectedPaths).ToList(); // CI paths are always protected; the handover only adds

        var acceptanceSpecs = AcceptanceSpecs(manifest, errors);
        var tokens = Tokens(manifest, files, errors);
        var criteria = Criteria(manifest, files, errors);
        var loopSpecs = LoopSpecs(manifest, errors);
        var references = References(manifest, files, errors);
        var (contracts, uncovered) = Contracts(manifest, files, errors);
        var ui = UiScreens(manifest, files, errors);
        var tests = Tests(manifest, files, errors);
        var (scenarioTests, scenarioSkipped, apiScenarios, entities) = ScenarioTests(manifest, files, errors);
        var dependencies = Dependencies(manifest, files, elements, errors);
        var propertyTests = PropertyTests(manifest, elements, errors);
        var (change, units) = Change(manifest, errors);
        var (uiUnchecked, uiRequired) = UiContractGaps(manifest, errors);
        var pobserve = PObserve(manifest, errors);
        var acceptanceChecks = AcceptanceChecksReader.Read(manifest, files, errors);
        var elementIds = resolved?.Elements.Select(e => e.Id).ToList() ?? [];
        var invariants = ReadInvariants(manifest, files, elementIds, errors);
        var relationshipDesigns = RelationshipDesignsReader.Read(manifest, files, elementIds, errors);
        var eventContracts = ReadEvents(manifest, files, resolved, errors);

        if (errors.Count > 0) Reject(handoverDir, errors);
        return new Handover(
            id!,
            "sha256:" + Convert.ToHexStringLower(SHA256.HashData(manifestBytes)),
            Core.ToList(elements),
            Core.ToList(decisions),
            Core.ToList(protectedPaths),
            Core.ToList(vocabulary),
            Core.ToList(Relationships(resolved!.Value, elements)),
            Core.ToList(acceptanceSpecs),
            // A change handover has no `work_item`: readers that want one item take the first unit's id.
            (Str(manifest, "work_item") ?? units.OrderBy(u => u.Order).ThenBy(u => u.Id, StringComparer.Ordinal).FirstOrDefault()?.Id) is { } workItem ? FSharpOption<string>.Some(workItem) : FSharpOption<string>.None,
            tokens,
            Str(manifest, "design_version") is { } version ? FSharpOption<string>.Some(version) : FSharpOption<string>.None,
            Core.ToList(criteria),
            Core.ToList(loopSpecs),
            Core.ToList(references),
            Core.ToList(contracts),
            Core.ToList(uncovered),
            Core.ToList(apiContracts),
            Str(manifest, "requirement_risk") switch
            {
                "low" => FSharpOption<RiskLevel>.Some(RiskLevel.Low),
                "medium" => FSharpOption<RiskLevel>.Some(RiskLevel.Medium),
                "high" or "critical" => FSharpOption<RiskLevel>.Some(RiskLevel.High),
                _ => FSharpOption<RiskLevel>.None
            },
            Str(manifest, "requirement_data_class") is ("public" or "internal" or "regulated") and { } dataClass
                ? FSharpOption<string>.Some(dataClass) : FSharpOption<string>.None,
            Core.ToList(ui),
            tests,
            Core.ToList(scenarioTests),
            Core.ToList(scenarioSkipped),
            Core.ToList(resolved!.Value.Interfaces),
            Core.ToList(apiContracts.OrderBy(c => c, StringComparer.Ordinal).Select(c => new UiText(c, Sha256(files[c]), files[c]))),
            dependencies,
            Core.ToList(apiScenarios),
            Core.ToList(entities),
            Core.ToList(propertyTests),
            change is null ? FSharpOption<string>.None : FSharpOption<string>.Some(change),
            Core.ToList(units),
            Core.ToList(uiUnchecked),
            uiRequired,
            Core.ToList(pobserve),
            acceptanceChecks,
            Core.ToList(invariants),
            Core.ToList(relationshipDesigns),
            Core.ToList(eventContracts));

        ResolvedModel? Fail(string error) { errors.Add(error); return null; }
    }

    /// `ui_unchecked` (element ids with UI and no screen in ui.json, never empty) and `ui_required` (true): both optional, written by designc only when
    /// they apply. A value of another shape is a reader error, like the other keys.
    private static (List<string> Unchecked, bool Required) UiContractGaps(Dictionary<string, object?> manifest, List<string> errors)
    {
        var unchecked_ = new List<string>();
        if (manifest.TryGetValue("ui_unchecked", out var raw))
        {
            if (raw is List<object?> list && list.Count > 0 && list.All(x => x is string { Length: > 0 })) unchecked_.AddRange(list.Cast<string>());
            else errors.Add("handover.yaml: ui_unchecked must be a non-empty list of element ids");
        }
        var required = false;
        if (manifest.TryGetValue("ui_required", out var req))
        {
            if (req is string s && bool.TryParse(s, out var b)) required = b;
            else errors.Add("handover.yaml: ui_required must be true or false");
        }
        return (unchecked_, required);
    }

    private static readonly string[] UnitKinds = ["requirement", "item"];

    /// `change` and `units` (a change handover, designc C5): the change's name and its units in build order. Both are optional; a handover
    /// with only `work_item` reads as before, with no units. The units are checked for shape here (a kind, a unique id and order); which
    /// elements they name is not checked against the model, since a unit may list design elements that own no code.
    private static (string? Change, List<HandoverUnit> Units) Change(Dictionary<string, object?> manifest, List<string> errors)
    {
        var change = Str(manifest, "change");
        if (change is not null && !Regex.IsMatch(change, "^[a-z0-9-]+$")) { errors.Add($"handover.yaml: change '{change}' is not [a-z0-9-]+"); change = null; }
        var units = new List<HandoverUnit>();
        if (!manifest.ContainsKey("units"))
        {
            if (change is not null) errors.Add("handover.yaml: change needs units");
            return (change, units);
        }
        foreach (var raw in List(manifest, "units"))
        {
            if (raw is not Dictionary<object, object?> u) { errors.Add("handover.yaml: every unit must be a mapping"); continue; }
            string? S(string k) => u.GetValueOrDefault(k)?.ToString();
            IEnumerable<string> L(string k) => (u.GetValueOrDefault(k) as List<object?> ?? []).Select(x => x?.ToString()).OfType<string>();
            var id = S("id");
            if (string.IsNullOrWhiteSpace(id)) { errors.Add("handover.yaml: every unit needs an id"); continue; }
            var kind = S("kind");
            if (kind is null || !UnitKinds.Contains(kind)) { errors.Add($"handover.yaml: unit {id}: kind '{kind}' is not requirement or item"); continue; }
            if (!int.TryParse(S("order"), out var order) || order < 1) { errors.Add($"handover.yaml: unit {id}: order must be a whole number from 1"); continue; }
            units.Add(new HandoverUnit(id, kind, order,
                string.IsNullOrWhiteSpace(S("jira")) ? FSharpOption<string>.None : FSharpOption<string>.Some(S("jira")!),
                Core.ToList(L("requirements")), Core.ToList(L("elements")), Core.ToList(L("in_scope")), Core.ToList(L("touches"))));
        }
        foreach (var g in units.GroupBy(u => u.Id).Where(g => g.Count() > 1)) errors.Add($"handover.yaml: unit {g.Key} is listed more than once");
        foreach (var g in units.GroupBy(u => u.Order).Where(g => g.Count() > 1)) errors.Add($"handover.yaml: units {string.Join(", ", g.Select(u => u.Id))} share order {g.Key}");
        if (units.Count == 0 && errors.Count == 0) errors.Add("handover.yaml: units is empty");
        return (change, units);
    }

    /// `ui`: the derived ui.json (designc.handover.ui/1). Each text copy it names must be a frozen file whose sha256 matches, each
    /// screen must be listed in `ui_screens`, and a spec must name the file its page lives in (the page test is always generated).
    /// The preview pictures are binary, so they are not in `files`: HandoverInput checks them against `Previews` when it freezes.
    private static List<UiScreen> UiScreens(Dictionary<string, object?> manifest, Dictionary<string, string> files, List<string> errors)
    {
        var screens = new List<UiScreen>();
        if (Str(manifest, "ui") is not { } path) return screens;
        if (!files.TryGetValue(path, out var json)) { errors.Add($"handover.yaml: ui '{path}' is not among the frozen files"); return screens; }
        var listed = List(manifest, "ui_screens").Select(x => x?.ToString()).OfType<string>().ToHashSet();
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.GetProperty("schema").GetString() != "designc.handover.ui/1") { errors.Add($"{path}: schema is not designc.handover.ui/1"); return screens; }
            // New-style overlay screens (named in a page's `overlays`) are rendered by their page: they need no page file of their own (a component in the page's file or in a file beside it).
            var overlayScreens = root.GetProperty("screens").EnumerateArray()
                .Where(x => x.TryGetProperty("overlays", out var o) && o.ValueKind == JsonValueKind.Array)
                .SelectMany(x => x.GetProperty("overlays").EnumerateArray().Select(o => o.GetString()!)).ToHashSet();
            foreach (var sc in root.GetProperty("screens").EnumerateArray())
            {
                var name = sc.GetProperty("screen").GetString()!;
                var isOverlay = overlayScreens.Contains(name);
                if (!listed.Contains(name)) errors.Add($"{path}: screen '{name}' is not in handover.yaml ui_screens");
                UiText? Text(JsonElement f, string what)
                {
                    var p = f.GetProperty("path").GetString()!;
                    var want = f.GetProperty("sha256").GetString()!;
                    if (!files.TryGetValue(p, out var text)) { errors.Add($"{path}: {what} '{p}' is not among the frozen files"); return null; }
                    if (Sha256(text) != want) { errors.Add($"{p} does not match the sha256 {path} names for it ({what} of screen '{name}')"); return null; }
                    return new UiText(p, want, text);
                }
                var spec = Text(sc.GetProperty("spec"), "spec");
                var template = Text(sc.GetProperty("template"), "template");
                var plannedNames = sc.GetProperty("components").EnumerateArray()
                    .Where(c => c.TryGetProperty("status", out var st) && st.ValueKind == JsonValueKind.String && st.GetString() == "planned")
                    .Select(c => c.GetProperty("name").GetString()!).ToList();
                var components = sc.GetProperty("components").EnumerateArray().Select(c => Text(c, $"component {c.GetProperty("name").GetString()}")).ToList();
                string? component = null, file = null;
                if (spec is not null)
                {
                    using var specDoc = JsonDocument.Parse(spec.Text);
                    component = specDoc.RootElement.TryGetProperty("component", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString() : null;
                    file = specDoc.RootElement.TryGetProperty("file", out var f) && f.ValueKind == JsonValueKind.String && f.GetString() is { Length: > 0 } v ? v : null;
                    if (isOverlay) { file ??= ""; }
                    if (file is null) errors.Add($"spec {spec.Path} has no file, so the page test cannot be generated");
                    if (component is null) errors.Add($"spec {spec.Path} has no component");
                }
                var previews = sc.GetProperty("previews").GetProperty("files").EnumerateObject()
                    .Select(p => (p.Name, p.Value.GetString()!)).OrderBy(p => p.Name, StringComparer.Ordinal).ToList();
                var holdout = sc.GetProperty("holdout") is { ValueKind: JsonValueKind.Object } h ? h.GetProperty("sha256").GetString() : null;
                var cases = sc.GetProperty("holdout_cases").EnumerateArray()
                    .Select(c => new UiHoldoutCase(c.GetProperty("criterion").GetString()!, c.GetProperty("case").GetInt32(), c.GetProperty("state").GetString()!, c.GetProperty("sha256").GetString()!)).ToList();
                // `machine` and `paths` are optional: a handover frozen before designc wrote them reads as it always did.
                var machine = sc.TryGetProperty("machine", out var m) && m.ValueKind == JsonValueKind.Object ? FSharpOption<string>.Some(m.GetRawText()) : FSharpOption<string>.None;
                var paths = sc.TryGetProperty("paths", out var ps) && ps.ValueKind == JsonValueKind.Array
                    ? ps.EnumerateArray().Select(p => new UiPath(Core.ToList(p.GetProperty("steps").EnumerateArray().Select(st =>
                        new UiPathStep(st.GetProperty("from").GetString()!, st.GetProperty("event").GetString()!, st.GetProperty("on").GetRawText(), st.GetProperty("to").GetString()!))),
                        p.GetProperty("target").GetString()!)).ToList()
                    : [];
                var overlays = sc.TryGetProperty("overlays", out var ov) && ov.ValueKind == JsonValueKind.Array
                    ? ov.EnumerateArray().Select(o => o.GetString()!).ToList()
                    : [];
                // `modal.components` is optional: copies of the pack manifests that provide modal behaviour, hash-checked like `components`. A handover without it reads as it always did.
                var modalItems = sc.TryGetProperty("modal", out var md) && md.ValueKind == JsonValueKind.Object && md.TryGetProperty("components", out var mc) && mc.ValueKind == JsonValueKind.Array
                    ? mc.EnumerateArray().ToList() : [];
                var modal = modalItems.Select(c => Text(c, $"modal component {c.GetProperty("name").GetString()}")).ToList();
                plannedNames.AddRange(modalItems.Where(c => c.TryGetProperty("status", out var st) && st.ValueKind == JsonValueKind.String && st.GetString() == "planned").Select(c => c.GetProperty("name").GetString()!));
                // `layout` is optional (popups only): the planned file for the popup's component. A handover without it reads as it always did; an unsafe path is refused.
                var layout = FSharpOption<UiLayoutPlan>.None;
                if (sc.TryGetProperty("layout", out var lay) && lay.ValueKind == JsonValueKind.Object)
                {
                    var lf = lay.TryGetProperty("file", out var lfv) && lfv.ValueKind == JsonValueKind.String ? lfv.GetString()! : "";
                    if (lf.Length == 0 || Path.IsPathRooted(lf) || lf.StartsWith('/') || lf.Contains('\\') || lf.Split('/').Contains("..") || lf.Split('/').Contains(""))
                        errors.Add($"{path}: screen '{name}' layout file '{lf}' must be a relative path inside the repo (no '..', no absolute path, not empty)");
                    else layout = FSharpOption<UiLayoutPlan>.Some(new UiLayoutPlan(lf, lay.TryGetProperty("shared", out var lsh) && lsh.ValueKind == JsonValueKind.True, FSharpOption<string>.None, FSharpOption<string>.None));
                }
                if (spec is null || template is null || components.Any(c => c is null) || modal.Any(c => c is null) || component is null || file is null) continue;
                screens.Add(new UiScreen(name, component, file, spec, template, Core.ToList(components.Select(c => c!)), Core.ToList(previews.Select(p => Tuple.Create(p.Name, p.Item2))),
                    holdout is null ? FSharpOption<string>.None : FSharpOption<string>.Some(holdout), Core.ToList(cases), Core.ToList(plannedNames), machine, Core.ToList(paths), Core.ToList(overlays), Core.ToList(modal.Select(c => c!)), FSharpOption<string>.None, FSharpOption<UiMachineInfo>.None, layout));
            }
        }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException) { errors.Add($"{path}: {e.Message}"); }
        return screens;
    }

    /// `scenario_tests`: the derived scenarios.json (designc.handover.scenarios/1). Empty when handover.yaml has no such key. Each screen's
    /// generated test must be a frozen file whose sha256 matches; the Factory runs the text as written and never regenerates it.
    private static (List<ScenarioScreen>, List<Tuple<string, string>>, List<ApiScenario>, List<EntityDef>) ScenarioTests(Dictionary<string, object?> manifest, Dictionary<string, string> files, List<string> errors)
    {
        var screens = new List<ScenarioScreen>();
        var skipped = new List<Tuple<string, string>>();
        var api = new List<ApiScenario>();
        var entities = new List<EntityDef>();
        if (Str(manifest, "scenario_tests") is not { } path) return (screens, skipped, api, entities);
        if (!files.TryGetValue(path, out var json)) { errors.Add($"handover.yaml: scenario_tests '{path}' is not among the frozen files"); return (screens, skipped, api, entities); }
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            var schema = root.GetProperty("schema").GetString();
            if (schema is not ("designc.handover.scenarios/1" or "designc.handover.scenarios/2" or "designc.handover.scenarios/3")) { errors.Add($"{path}: schema is not designc.handover.scenarios/1, designc.handover.scenarios/2 or designc.handover.scenarios/3"); return (screens, skipped, api, entities); }
            foreach (var sc in root.GetProperty("screens").EnumerateArray())
            {
                var name = sc.GetProperty("screen").GetString()!;
                var test = sc.GetProperty("test");
                var p = test.GetProperty("path").GetString()!;
                var want = test.GetProperty("sha256").GetString()!;
                if (!files.TryGetValue(p, out var text)) { errors.Add($"{path}: scenario test '{p}' is not among the frozen files"); continue; }
                if (Sha256(text) != want) { errors.Add($"{p} does not match the sha256 {path} names for it (scenario test of screen '{name}')"); continue; }
                var scenarios = sc.GetProperty("scenarios").EnumerateArray().Select(c =>
                {
                    // A scenario that only checks what the screen shows has no operation: no request is waited for.
                    var op = c.TryGetProperty("operation", out var o) ? o : (JsonElement?)null;
                    return new ScenarioRef(c.GetProperty("id").GetString()!,
                        op is { } x ? FSharpOption<Tuple<string, string, string>>.Some(Tuple.Create(x.GetProperty("id").GetString()!, x.GetProperty("method").GetString()!, x.GetProperty("path").GetString()!)) : FSharpOption<Tuple<string, string, string>>.None,
                        Core.ToList(c.GetProperty("examples").EnumerateArray().Select(e => Tuple.Create(e.GetProperty("index").GetInt32(), e.GetProperty("title").GetString()!))));
                }).ToList();
                screens.Add(new ScenarioScreen(name, sc.GetProperty("component").GetString()!, new UiText(p, want, text), Core.ToList(scenarios)));
            }
            foreach (var k in root.GetProperty("skipped").EnumerateArray())
                skipped.Add(Tuple.Create(k.GetProperty("scenario").GetString()!, k.GetProperty("reason").GetString()!));
            if (schema is "designc.handover.scenarios/2" or "designc.handover.scenarios/3")
            {
                static string Canon(JsonElement e) => System.Text.Json.Nodes.JsonNode.Parse(e.GetRawText())!.ToJsonString();
                static Microsoft.FSharp.Collections.FSharpList<Tuple<string, Microsoft.FSharp.Collections.FSharpList<string>>> Rows(JsonElement o) =>
                    Core.ToList(o.EnumerateObject().Select(p => Tuple.Create(p.Name, Core.ToList(p.Value.EnumerateArray().Select(Canon)))));
                // A /3 request holds JSON scalars; path and query values become their text (a string as is, a number or bool as its JSON text).
                static Microsoft.FSharp.Collections.FSharpList<Tuple<string, string>> Scalars(JsonElement o) =>
                    Core.ToList(o.EnumerateObject().Where(p => p.Value.ValueKind != JsonValueKind.Null)
                        .Select(p => Tuple.Create(p.Name, p.Value.ValueKind == JsonValueKind.String ? p.Value.GetString()! : p.Value.GetRawText())));
                static FSharpOption<ApiRequest> Request(JsonElement e) =>
                    e.TryGetProperty("request", out var r)
                        ? FSharpOption<ApiRequest>.Some(new ApiRequest(r.TryGetProperty("body", out var b) ? FSharpOption<string>.Some(Canon(b)) : FSharpOption<string>.None,
                            Scalars(r.GetProperty("path")), Scalars(r.GetProperty("query"))))
                        : FSharpOption<ApiRequest>.None;
                if (root.TryGetProperty("api", out var apis))
                    foreach (var a in apis.EnumerateArray())
                    {
                        var op = a.GetProperty("operation");
                        var examples = a.GetProperty("examples").EnumerateArray().Select(e => new ApiExample(e.GetProperty("index").GetInt32(), e.GetProperty("title").GetString()!,
                            Rows(e.GetProperty("given")), Rows(e.GetProperty("then")), Request(e))).ToList();
                        var id = a.GetProperty("id").GetString()!;
                        api.Add(new ApiScenario(id, a.GetProperty("path").GetString()!, a.GetProperty("sha256").GetString()!, op.GetProperty("id").GetString()!,
                            op.GetProperty("method").GetString()!, op.GetProperty("path").GetString()!, Core.ToList(examples)));
                        // An example without a request (every /2 example) cannot be turned into a call.
                        if (examples.Any(e => FSharpOption<ApiRequest>.get_IsNone(e.Request))) skipped.Add(Tuple.Create(id, ApiNeedsRequest));
                    }
                if (root.TryGetProperty("entities", out var ents))
                    foreach (var e in ents.EnumerateArray())
                        entities.Add(new EntityDef(e.GetProperty("id").GetString()!, e.GetProperty("pack").GetString()!, e.GetProperty("name").GetString()!, e.GetProperty("version").GetInt32(),
                            Core.ToList(e.GetProperty("fields").EnumerateArray().Select(f => Tuple.Create(f.GetProperty("name").GetString()!, f.GetProperty("type").GetString()!)))));
            }
        }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException) { errors.Add($"{path}: {e.Message}"); }
        return (screens, skipped, api, entities);
    }

    /// The reason an API scenario example is listed as skipped: scenarios/2 carries rows but no request, and a /3 example may have none.
    public const string ApiNeedsRequest = "needs designc scenarios/3: the example has no request";

    /// `tests`: the derived tests.json (designc.handover.tests/1). None when handover.yaml has no `tests` key; any other schema is refused.
    private static FSharpOption<TestMap> Tests(Dictionary<string, object?> manifest, Dictionary<string, string> files, List<string> errors)
    {
        if (Str(manifest, "tests") is not { } path) return FSharpOption<TestMap>.None;
        if (!files.TryGetValue(path, out var json)) { errors.Add($"handover.yaml: tests '{path}' is not among the frozen files"); return FSharpOption<TestMap>.None; }
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.GetProperty("schema").GetString() != "designc.handover.tests/1") { errors.Add($"{path}: schema is not designc.handover.tests/1"); return FSharpOption<TestMap>.None; }
            static FSharpOption<string> Opt(JsonElement e, string key) =>
                e.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? FSharpOption<string>.Some(v.GetString()!) : FSharpOption<string>.None;
            Microsoft.FSharp.Collections.FSharpList<NamedTest> Named(JsonElement arr) => Core.ToList(arr.EnumerateArray()
                .Select(t => new NamedTest(t.GetProperty("kind").GetString()!, t.GetProperty("path").GetString()!, Opt(t, "command"), Opt(t, "via"))));
            var elements = root.GetProperty("elements").EnumerateArray()
                .Select(e => new ElementTests(e.GetProperty("element").GetString()!, Opt(e, "repo"), Named(e.GetProperty("fail_to_pass")), Named(e.GetProperty("pass_to_pass")))).ToList();
            var unmapped = root.GetProperty("unmapped").EnumerateArray()
                .Select(u => Tuple.Create(u.GetProperty("element").GetString()!, u.GetProperty("reason").GetString()!)).ToList();
            return FSharpOption<TestMap>.Some(new TestMap(Core.ToList(elements), Core.ToList(unmapped)));
        }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException) { errors.Add($"{path}: {e.Message}"); return FSharpOption<TestMap>.None; }
    }

    /// `dependencies`: the derived dependencies.json (designc.handover.dependencies/1). None when handover.yaml has no `dependencies` key;
    /// any other schema is refused. Each entry is checked against the code-backed elements, and every code-backed element must be listed.
    private static FSharpOption<Microsoft.FSharp.Collections.FSharpList<ElementAllows>> Dependencies(Dictionary<string, object?> manifest, Dictionary<string, string> files, List<ElementSpec> elements, List<string> errors)
    {
        var none = FSharpOption<Microsoft.FSharp.Collections.FSharpList<ElementAllows>>.None;
        if (Str(manifest, "dependencies") is not { } path) return none;
        if (!files.TryGetValue(path, out var json)) { errors.Add($"handover.yaml: dependencies '{path}' is not among the frozen files"); return none; }
        var before = errors.Count;
        var result = new List<ElementAllows>();
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.GetProperty("schema").GetString() != "designc.handover.dependencies/1") { errors.Add($"{path}: schema is not designc.handover.dependencies/1"); return none; }
            var byId = elements.ToDictionary(e => e.Id.Value, StringComparer.Ordinal);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var entry in root.GetProperty("elements").EnumerateArray())
            {
                var id = entry.GetProperty("element").GetString()!;
                var where = $"dependencies.json: '{id}'";
                if (!byId.TryGetValue(id, out var spec)) { errors.Add($"{where} is not a code-backed element of elements.json"); continue; }
                if (!seen.Add(id)) { errors.Add($"{where} is listed twice"); continue; }
                var code = entry.GetProperty("code").EnumerateArray().Select(c => c.GetString()!).ToList();
                if (!code.SequenceEqual(spec.CodeAreas.Select(a => a.Value))) errors.Add($"{where} code {string.Join(", ", code)} does not match elements.json ({string.Join(", ", spec.CodeAreas.Select(a => a.Value))})");
                var repo = entry.TryGetProperty("repo", out var r) && r.ValueKind == JsonValueKind.String ? r.GetString() : null;
                var wantRepo = spec.Repo is { } sr ? sr.Value : null;
                if (repo != wantRepo) errors.Add($"{where} repo '{repo}' does not match elements.json ('{wantRepo}')");
                var allows = new List<ElementId>();
                foreach (var a in entry.GetProperty("allows").EnumerateArray().Select(a => a.GetString()!))
                {
                    if (a == id) errors.Add($"{where} allows itself");
                    else if (!byId.ContainsKey(a)) errors.Add($"{where} allows '{a}', which is not a code-backed element");
                    else allows.Add(ElementId.NewElementId(a));
                }
                result.Add(new ElementAllows(ElementId.NewElementId(id), Core.ToList(allows)));
            }
            foreach (var e in elements.Where(e => !seen.Contains(e.Id.Value)))
                errors.Add($"dependencies.json: '{e.Id.Value}' is not listed (designc lists every code-backed element)");
        }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException) { errors.Add($"{path}: {e.Message}"); return none; }
        return errors.Count > before ? none : FSharpOption<Microsoft.FSharp.Collections.FSharpList<ElementAllows>>.Some(Core.ToList(result));
    }

    /// `invariants`: the derived invariants.json (designc.handover.invariants/1). Empty when handover.yaml has no `invariants` key (no taste rules);
    /// any other schema, an unknown severity or rule kind (the menu is closed: see `Invariants`), a duplicate id or a scope naming an unknown element is refused.
    private static List<ModelInvariant> ReadInvariants(Dictionary<string, object?> manifest, Dictionary<string, string> files, IEnumerable<string> modelElementIds, List<string> errors)
    {
        var result = new List<ModelInvariant>();
        if (Str(manifest, "invariants") is not { } path) return result;
        if (!files.TryGetValue(path, out var json)) { errors.Add($"handover.yaml: invariants '{path}' is not among the frozen files"); return result; }
        var before = errors.Count;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.GetProperty("schema").GetString() != "designc.handover.invariants/1") { errors.Add($"{path}: schema is not designc.handover.invariants/1"); return result; }
            // Scope names any element of elements.json (the resolved model), not only the code-backed ones the reader keeps as specs.
            var known = modelElementIds.ToHashSet(StringComparer.Ordinal);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var index = 0;
            foreach (var entry in root.GetProperty("invariants").EnumerateArray())
            {
                index++;
                // A required string: JSON null (or any non-string) is refused naming the field, never read as a missing value.
                string? Field(string name, string at, bool allowEmpty = false)
                {
                    if (entry.ValueKind == JsonValueKind.Object && entry.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && v.GetString() is { } text && (allowEmpty || text.Length > 0)) return text;
                    errors.Add($"{at} '{name}' must be {(allowEmpty ? "a string" : "a non-empty string")}");
                    return null;
                }
                var id = Field("id", $"invariants.json: entry {index}");
                var where = $"invariants.json: '{id ?? "#" + index}'";
                if (id is not null && !seen.Add(id)) errors.Add($"{where} is listed twice");
                var severity = Field("severity", where);
                if (severity is not null && severity is not ("hard" or "soft")) errors.Add($"{where} severity '{severity}' is not hard or soft");
                var rule = Field("rule", where);
                if (rule is not null && rule != Factory.Core.Invariants.ruleName(InvariantRule.StructuredLogging)) errors.Add($"{where} rule '{rule}' is not on the menu ({string.Join(", ", Factory.Core.Invariants.ruleNames)})");
                var why = Field("why", where, true);
                var fix = Field("fix", where, true);
                var scope = new List<string>();
                foreach (var s in entry.GetProperty("scope").EnumerateArray())
                {
                    if (s.ValueKind != JsonValueKind.String || s.GetString() is not { Length: > 0 } name) { errors.Add($"{where} scope entries must be non-empty strings"); continue; }
                    scope.Add(name);
                    if (!known.Contains(name)) errors.Add($"{where} scope '{name}' is not an element of elements.json");
                }
                if (errors.Count == before)
                    result.Add(new ModelInvariant(id!, severity == "hard" ? InvariantSeverity.Hard : InvariantSeverity.Soft, why!, fix!,
                        Core.ToList(scope.Select(ElementId.NewElementId)), InvariantRule.StructuredLogging));
            }
        }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException) { errors.Add($"{path}: {e.Message}"); return []; }
        return errors.Count > before ? [] : result;
    }

    public static string Sha256(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    /// The criteria `acceptance` lists, each from its frozen `acceptance/<id>.yaml` (its `element` key says what it is about).
    private static List<AcceptanceCriterion> Criteria(Dictionary<string, object?> manifest, Dictionary<string, string> files, List<string> errors)
    {
        var criteria = new List<AcceptanceCriterion>();
        foreach (var id in List(manifest, "acceptance").Select(a => a?.ToString()).OfType<string>())
        {
            var rel = files.Keys.FirstOrDefault(k => Regex.IsMatch(k, $@"^acceptance/{Regex.Escape(id)}\.ya?ml$"));
            if (rel is null) { errors.Add($"acceptance criterion {id} is listed but its file is not frozen"); continue; }
            var element = Yaml.Deserialize<Dictionary<string, object?>>(files[rel])?.GetValueOrDefault("element")?.ToString();
            if (element is null) { errors.Add($"{rel}: element is required"); continue; }
            criteria.Add(new AcceptanceCriterion(id, element, files[rel]));
        }
        return criteria;
    }

    /// `contracts`: `{result, agents: {<agent id>: <policy path>}, uncontracted: [ids]}` (absent in an older handover). Each
    /// policy must be a frozen file (so it was hash-checked above). `Uncovered` lists the agents in `agents.json` that act on
    /// their own (any autonomy but `suggest`) with neither a policy nor a place in `uncontracted`.
    private static (List<AgentContract>, List<string>) Contracts(Dictionary<string, object?> manifest, Dictionary<string, string> files, List<string> errors)
    {
        var contracts = new List<AgentContract>();
        var section = manifest.GetValueOrDefault("contracts") as Dictionary<object, object?>;
        if (section?.GetValueOrDefault("agents") is Dictionary<object, object?> map)
            foreach (var (k, v) in map)
            {
                var policy = v?.ToString();
                if (policy is null || !files.TryGetValue(policy, out var text)) { errors.Add($"handover.yaml: the contract for {k} names '{policy}', which is not among the frozen files"); continue; }
                contracts.Add(new AgentContract(k.ToString()!, policy, Hash16(text)));
            }
        var uncontracted = (section?.GetValueOrDefault("uncontracted") as List<object?> ?? []).Select(u => u?.ToString()).OfType<string>().ToHashSet();
        var uncovered = new List<string>();
        var agentsPath = Str(manifest, "agents");
        if (agentsPath is not null && files.TryGetValue(agentsPath, out var agentsJson))
        {
            try
            {
                using var doc = JsonDocument.Parse(agentsJson);
                foreach (var a in doc.RootElement.GetProperty("agents").EnumerateArray())
                {
                    var id = a.GetProperty("id").GetString()!;
                    var suggest = a.TryGetProperty("autonomy", out var au) && au.GetString() == "suggest";
                    if (!suggest && !uncontracted.Contains(id) && !contracts.Any(c => c.Agent == id)) uncovered.Add(id);
                }
            }
            catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException) { errors.Add($"agents.json: {e.Message}"); }
        }
        return (contracts, uncovered);
    }

    /// `property_tests` (designc PR #61): `[{element, property, operation, key?}]`, one line after `p_tests`, absent when empty. Only `idempotent` is
    /// known; an entry for another property is ignored (a newer designc may carry more), so an old reader never fails on a new property. The element
    /// must be one of elements.json; `key` is the request header carrying the idempotency key and is left out when the design names none.
    private static List<PropertyTest> PropertyTests(Dictionary<string, object?> manifest, List<ElementSpec> elements, List<string> errors)
    {
        var tests = new List<PropertyTest>();
        var known = elements.Select(e => e.Id.Value).ToHashSet(StringComparer.Ordinal);
        foreach (var entry in List(manifest, "property_tests").OfType<Dictionary<object, object?>>())
        {
            var element = entry.GetValueOrDefault("element")?.ToString();
            var property = entry.GetValueOrDefault("property")?.ToString();
            var operation = entry.GetValueOrDefault("operation")?.ToString();
            var key = entry.GetValueOrDefault("key")?.ToString();
            if (property != "idempotent") continue;
            if (string.IsNullOrWhiteSpace(element) || string.IsNullOrWhiteSpace(operation)) { errors.Add("handover.yaml: every property test needs element, property and operation"); continue; }
            if (!known.Contains(element)) { errors.Add($"handover.yaml: property test element '{element}' is not an element of elements.json"); continue; }
            if (!string.IsNullOrEmpty(key) && !Regex.IsMatch(key, "^[A-Za-z0-9-]+$")) { errors.Add($"handover.yaml: property test key '{key}' is not a header name"); continue; }
            if (tests.Any(t => t.Element == element && t.Operation == operation)) { errors.Add($"handover.yaml: property test {property} of {element} {operation} is listed twice"); continue; }
            tests.Add(new PropertyTest(element, property, operation, string.IsNullOrEmpty(key) ? FSharpOption<string>.None : FSharpOption<string>.Some(key)));
        }
        return tests;
    }

    /// `pobserve` (designc docs/p-conformance.md): `[{spec, events, elements}]`, the P spec monitors the run's logs must satisfy, absent when empty.
    /// A spec name is a plain P identifier because it is put on a command line.
    private static List<PObserveSpec> PObserve(Dictionary<string, object?> manifest, List<string> errors)
    {
        var specs = new List<PObserveSpec>();
        foreach (var entry in List(manifest, "pobserve").OfType<Dictionary<object, object?>>())
        {
            var spec = entry.GetValueOrDefault("spec")?.ToString();
            if (spec is null || !Regex.IsMatch(spec, @"^[A-Za-z_]\w*$")) { errors.Add($"handover.yaml: pobserve spec '{spec}' is not a P identifier"); continue; }
            if (specs.Any(s => s.Spec == spec)) { errors.Add($"handover.yaml: pobserve spec '{spec}' is listed twice"); continue; }
            List<string> Names(string key) => (entry.GetValueOrDefault(key) as List<object?> ?? []).Select(x => x?.ToString() ?? "").Where(x => x.Length > 0).ToList();
            specs.Add(new PObserveSpec(spec, Core.ToList(Names("events")), Core.ToList(Names("elements"))));
        }
        return specs;
    }

    /// `references`: `[{key, kind}]` or `[{key, kind, map}]`, no machine paths. A key is a plain name and appears once.
    /// `map` (designc 1cb376c) names the reference's frozen code map: a relative path without `..` that is one of the frozen files (so it was hash-checked above).
    private static List<Reference> References(Dictionary<string, object?> manifest, Dictionary<string, string> files, List<string> errors)
    {
        var refs = new List<Reference>();
        foreach (var entry in List(manifest, "references").OfType<Dictionary<object, object?>>())
        {
            var key = entry.GetValueOrDefault("key")?.ToString();
            var kind = entry.GetValueOrDefault("kind")?.ToString();
            if (string.IsNullOrWhiteSpace(key) || string.IsNullOrWhiteSpace(kind)) { errors.Add("handover.yaml: every reference needs key and kind"); continue; }
            if (refs.Any(r => r.Key == key)) { errors.Add($"handover.yaml: reference '{key}' is listed twice"); continue; }
            var map = entry.GetValueOrDefault("map")?.ToString();
            if (map is not null)
            {
                var plain = !Path.IsPathRooted(map) && !map.Contains('\\') && !map.Split('/').Contains("..");
                if (!plain) { errors.Add($"handover.yaml: reference '{key}' map '{map}' must be a relative path without '..'"); continue; }
                if (!files.ContainsKey(map)) { errors.Add($"handover.yaml: reference '{key}' map '{map}' is not among the frozen files"); continue; }
            }
            refs.Add(new Reference(key, kind, map is null ? FSharpOption<string>.None : FSharpOption<string>.Some(map)));
        }
        return refs;
    }

    /// `contracts_api`: OpenAPI files the handover pins. Each must be a frozen file (so it was hash-checked above).
    /// Not `contracts`, which holds compiled agent policies. Absent in an older handover.
    private static List<string> ApiContracts(Dictionary<string, object?> manifest, Dictionary<string, string> files, List<string> errors)
    {
        var paths = List(manifest, "contracts_api").OfType<string>().ToList();
        foreach (var c in paths.Where(c => !files.ContainsKey(c))) errors.Add($"handover.yaml: contracts_api '{c}' is not among the frozen files");
        return paths;
    }

    /// `loop_specs`: each must be one of the frozen `specs`, so the agent's loop never runs a file the gate did not freeze.
    private static List<string> LoopSpecs(Dictionary<string, object?> manifest, List<string> errors)
    {
        var specs = List(manifest, "specs").OfType<string>().ToHashSet();
        var loop = List(manifest, "loop_specs").OfType<string>().ToList();
        foreach (var l in loop.Where(l => !specs.Contains(l))) errors.Add($"handover.yaml: loop spec '{l}' is not among the frozen specs");
        return loop;
    }

    /// The frozen token file named by `tokens`, as text; absent when the handover names none.
    private static FSharpOption<string> Tokens(Dictionary<string, object?> manifest, Dictionary<string, string> files, List<string> errors)
    {
        if (Str(manifest, "tokens") is not { } path) return FSharpOption<string>.None;
        if (files.TryGetValue(path, out var text)) return FSharpOption<string>.Some(text);
        errors.Add($"handover.yaml: tokens '{path}' is not among the frozen files");
        return FSharpOption<string>.None;
    }

    /// The `specs` paths with the hash `files` records for each (the integrity loop above already proved the text).
    private static List<AcceptanceSpec> AcceptanceSpecs(Dictionary<string, object?> manifest, List<string> errors)
    {
        var hashes = List(manifest, "files").OfType<Dictionary<object, object?>>()
            .Where(f => f.GetValueOrDefault("path") is string && f.GetValueOrDefault("hash") is not null)
            .ToDictionary(f => (string)f["path"]!, f => f["hash"]!.ToString()!, StringComparer.Ordinal);
        var specs = new List<AcceptanceSpec>();
        foreach (var path in List(manifest, "specs").OfType<string>())
        {
            if (hashes.TryGetValue(path, out var hash)) specs.Add(new AcceptanceSpec(path, hash));
            else errors.Add($"handover.yaml: spec '{path}' is not among the frozen files");
        }
        return specs;
    }

    /// How a decision's check runs, from its command: `p check` is the P checker, `designc check`
    /// is the model lint, anything else is a script.
    public static string CheckKind(string run) =>
        run.TrimStart() switch
        {
            var r when r.StartsWith("p check", StringComparison.Ordinal) => "p",
            var r when r.StartsWith("designc check", StringComparison.Ordinal) => "lint",
            _ => "script",
        };

    /// Designc's hash16 (rules.py / core.js): two 32-bit FNV-1a passes over the UTF-16 code units.
    public static string Hash16(string s) => Factory.Core.Hash16.compute(s);

    /// One end of a typed relationship (/3 `interfaces`). `schema`/`fields` are not read: codegen reads the OpenAPI file.
    private sealed record InterfaceJson(string? Role, RelationshipJson? Rel, string? Kind, string? Id, string? Method, string? Path, string? File, string? Pack, string? Name, string? Version);
    private sealed record ElementJson(string Id, string Name, string Kind, List<string>? Code, string? Risk, [property: JsonPropertyName("in_scope")] bool? InScope, string? Repo = null, List<InterfaceJson>? Interfaces = null, string? Why = null, List<GapJson>? Gaps = null, [property: JsonPropertyName("code_from")] string? CodeFrom = null);
    private sealed record GapJson(string? Intent, string? Missing);
    private sealed record RelationshipJson(string From, string To);
    private sealed record ElementsJson(string? Schema, List<ElementJson>? Elements, List<RelationshipJson>? Relationships, List<string>? Events, List<string>? Reserved);
    private static List<EventContract> ReadEvents(Dictionary<string, object?> manifest, Dictionary<string, string> files, ResolvedModel? resolved, List<string> errors) =>
        EventContractsReader.Read(manifest, files, resolved?.Elements.Select(e => e.Id) ?? [], resolved?.Interfaces ?? [], errors);

    private readonly record struct ResolvedModel(List<ElementJson> Elements, List<RelationshipJson> Relationships, List<string> Events, List<string> Reserved, List<ElementInterface> Interfaces);

    /// /1 is the design handover; /2 is an item handover (adds `in_scope` per element and `reserved` paths); /3 adds typed `interfaces`.
    private static readonly string[] ElementsSchemas = ["designc.handover.elements/1", "designc.handover.elements/2", "designc.handover.elements/3"];

    private static readonly string[] InterfaceRoles = ["calls", "serves", "publishes", "consumes"];

    private static List<ElementInterface> Interfaces(List<ElementJson> elements, List<string> apiContracts, List<string> errors)
    {
        var all = new List<ElementInterface>();
        foreach (var e in elements)
            foreach (var i in e.Interfaces ?? [])
            {
                var where = $"element '{e.Id}' interface '{i.Id}'";
                if (i.Role is null || !InterfaceRoles.Contains(i.Role)) { errors.Add($"elements.json: {where}: role '{i.Role}' is not calls, serves, publishes or consumes"); continue; }
                var wantKind = i.Role is "calls" or "serves" ? "operation" : "event";
                if (i.Kind != wantKind) { errors.Add($"elements.json: {where}: role '{i.Role}' needs kind '{wantKind}', not '{i.Kind}'"); continue; }
                if (i.Rel is null || string.IsNullOrWhiteSpace(i.Id) || string.IsNullOrWhiteSpace(i.Version)) { errors.Add($"elements.json: {where}: rel, id and version are required"); continue; }
                if (i.Kind == "operation" && (i.File is null || !apiContracts.Contains(i.File)))
                { errors.Add($"elements.json: {where}: file '{i.File}' is not one of contracts_api"); continue; }
                all.Add(new ElementInterface(e.Id, i.Role, i.Rel.From, i.Rel.To, i.Kind, i.Id,
                    i.Method is null ? FSharpOption<string>.None : FSharpOption<string>.Some(i.Method),
                    i.Path is null ? FSharpOption<string>.None : FSharpOption<string>.Some(i.Path),
                    i.File is null ? FSharpOption<string>.None : FSharpOption<string>.Some(i.File),
                    i.Version));
            }
        foreach (var g in all.GroupBy(i => (i.From, i.To, i.Id)).Where(g => g.Select(i => i.Version).Distinct().Count() > 1))
            errors.Add($"elements.json: {g.Key.Id} on {g.Key.From} → {g.Key.To}: the two ends disagree on version");
        return all;
    }

    private static ResolvedModel? ParseElements(string json, List<string> apiContracts, List<string> errors)
    {
        ElementsJson? doc;
        try { doc = JsonSerializer.Deserialize<ElementsJson>(json, new JsonSerializerOptions(JsonSerializerDefaults.Web)); }
        catch (JsonException ex) { errors.Add($"elements.json: {ex.Message}"); return null; }
        if (doc?.Schema is null || !ElementsSchemas.Contains(doc.Schema)) { errors.Add($"elements.json: schema '{doc?.Schema}' is not {string.Join(" or ", ElementsSchemas)}"); return null; }
        if (doc.Schema != "designc.handover.elements/3" && (doc.Elements ?? []).Any(e => e.Interfaces is not null))
        { errors.Add($"elements.json: interfaces are only allowed in designc.handover.elements/3, not {doc.Schema}"); return null; }
        var elements = doc.Elements ?? [];
        return new ResolvedModel(elements, doc.Relationships ?? [], doc.Events ?? [], doc.Reserved ?? [], Interfaces(elements, apiContracts, errors));
    }

    /// The model's relationships between elements that own code (the others cannot be crossed by a task).
    private static List<Relationship> Relationships(ResolvedModel model, List<ElementSpec> owners)
    {
        var ids = owners.Select(o => o.Id.Value).ToHashSet();
        return model.Relationships
            .Where(r => ids.Contains(r.From) && ids.Contains(r.To))
            .Select(r => new Relationship(ElementId.NewElementId(r.From), ElementId.NewElementId(r.To)))
            .Distinct().ToList();
    }

    private static List<ElementSpec> Elements(ResolvedModel model, List<string> errors)
    {
        var specs = new List<ElementSpec>();
        var ids = model.Elements.Select(x => x.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var e in model.Elements)
        {
            // L7: an element whose code is inherited (designc `code_from`) carries its container's areas. Parent and child sharing areas is
            // by design, and nothing here rejects overlapping areas between elements; only a code_from that names nothing is refused.
            if (e.CodeFrom is not null && !ids.Contains(e.CodeFrom)) errors.Add($"elements.json: '{e.Id}' takes its code from '{e.CodeFrom}', which is not an element of the handover");
            if (e.CodeFrom is not null && e.Code is null) errors.Add($"elements.json: '{e.Id}' names code_from '{e.CodeFrom}' but carries no code");
            // A container or component the work item may build is kept even without code, so the Factory's preflight can name it.
            var buildable = e.Kind is "container" or "component" && (e.InScope ?? true);
            if (e.Code is null && !buildable) continue;
            var risk = e.Risk switch
            {
                "low" => RiskLevel.Low,
                "medium" => RiskLevel.Medium,
                "high" => RiskLevel.High,
                null when e.Code is null => RiskLevel.Low, // no code: nothing to risk-rate, preflight stops it
                null => Fail<RiskLevel>($"element '{e.Name}' declares code but no risk"),
                var other => Fail<RiskLevel>($"element '{e.Name}': risk '{other}' is not low, medium or high"),
            };
            var areas = Patterns(e.Code ?? [], $"element '{e.Name}' code", errors);
            if (risk is not null) specs.Add(new ElementSpec(ElementId.NewElementId(e.Id), e.Name, Core.ToList(areas), risk, e.InScope ?? true, string.IsNullOrWhiteSpace(e.Repo) ? FSharpOption<string>.None : FSharpOption<string>.Some(e.Repo), string.IsNullOrWhiteSpace(e.Why) ? FSharpOption<string>.None : FSharpOption<string>.Some(e.Why.Trim()),
                Core.ToList((e.Gaps ?? []).Where(g => !string.IsNullOrWhiteSpace(g.Intent)).Select(g => new ElementGap(g.Intent!.Trim(), g.Missing?.Trim() ?? ""))),
                string.IsNullOrWhiteSpace(e.Kind) ? FSharpOption<string>.None : FSharpOption<string>.Some(e.Kind)));
        }
        return specs;

        T? Fail<T>(string error) where T : class { errors.Add(error); return null; }
    }

    private static BoundDecision Decision(string id, Dictionary<string, object?> yaml, Dictionary<string, string> byName, List<string> errors)
    {
        if (Str(yaml, "id") != id) errors.Add($"decision {id}: file says id '{Str(yaml, "id")}'");
        if (Str(yaml, "status") != "bound") errors.Add($"decision {id} is listed in the handover but is not bound");
        var binds = new List<ElementId>();
        foreach (var name in List(yaml, "binds").Select(b => b?.ToString()).OfType<string>())
        {
            if (byName.TryGetValue(name, out var el)) binds.Add(ElementId.NewElementId(el));
            else errors.Add($"{id} binds '{name}', which is not an element in the model");
        }
        var checks = new List<DecisionCheck>();
        foreach (var (entry, i) in List(yaml, "checks").Select((c, i) => (c, i)))
        {
            if (entry is null) continue; // an empty entry was skipped before check objects existed; keep that
            var (run, checkId, error) = Check(entry);
            if (run is null) { errors.Add($"decision {id} checks[{i}]: {error}"); continue; }
            if (run.StartsWith("TODO", StringComparison.Ordinal)) continue;
            checks.Add(DecisionCheckModule.create(CheckKind(run), run, checkId is null ? FSharpOption<string>.None : FSharpOption<string>.Some(checkId)));
        }
        return new BoundDecision(DecisionId.NewDecisionId(id), (Str(yaml, "statement") ?? "").Trim(), Core.ToList(binds), Core.ToList(checks));
    }

    /// designc records/1: a check is the command, or {id, run} (run required, id optional, no other keys).
    private static (string? Run, string? Id, string? Error) Check(object? entry)
    {
        switch (entry)
        {
            case string run when run.Trim().Length > 0: return (run.Trim(), null, null);
            case string: return (null, null, "a check needs a command");
            case Dictionary<object, object?> o:
                var extra = o.Keys.Select(k => k.ToString()).Where(k => k is not ("id" or "run")).ToList();
                if (extra.Count > 0) return (null, null, $"a check takes only id and run, not {string.Join(", ", extra)}");
                if (o.GetValueOrDefault("run") is not string command || command.Trim().Length == 0) return (null, null, "a check object needs a run (the command)");
                var checkId = o.GetValueOrDefault("id")?.ToString();
                if (checkId is not null && !CheckIdShape().IsMatch(checkId)) return (null, null, $"check id '{checkId}' must match [A-Za-z0-9._-]+");
                return (command.Trim(), checkId, null);
            default: return (null, null, "a check is a command string or {id, run}");
        }
    }

    [System.Text.RegularExpressions.GeneratedRegex("^[A-Za-z0-9._-]+$")]
    private static partial System.Text.RegularExpressions.Regex CheckIdShape();

    private static List<PathPattern> Patterns(IEnumerable<string> raw, string where, List<string> errors)
    {
        var list = new List<PathPattern>();
        foreach (var r in raw)
        {
            var parsed = PathPatternModule.create(r);
            if (parsed.IsOk) list.Add(parsed.ResultValue);
            else errors.Add($"{where}: {parsed.ErrorValue}");
        }
        return list;
    }

    private static readonly IDeserializer Yaml = new DeserializerBuilder().Build();
    private static string? Str(Dictionary<string, object?> d, string key) => d.GetValueOrDefault(key)?.ToString();
    private static IEnumerable<object?> List(Dictionary<string, object?> d, string key) => d.GetValueOrDefault(key) as List<object?> ?? [];

    private static void Reject(string dir, IEnumerable<string> errors) =>
        throw new FactoryRejectedException($"handover {Path.GetFileName(Path.TrimEndingDirectorySeparator(dir))} is malformed", errors.ToArray());
}
