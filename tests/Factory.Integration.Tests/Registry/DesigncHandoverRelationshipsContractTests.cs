using System.Text.Json.Nodes;
using Factory.Core;
using Factory.Harness.Registry;
using Xunit;
using FactoryCore = Factory.Core.Core;

namespace Factory.Integration.Tests.Registry;

/// The reader's half of designc's `designc.handover.relationships/1`: relationships.json becomes Handover.RelationshipDesigns,
/// with ends checked against every element of elements.json (an external end is allowed). It feeds briefs only: the allowed edges
/// (Handover.Relationships) are the same with and without it.
public class DesigncHandoverRelationshipsContractTests
{
    private const string Pricing = "Fares Platform/Pricing";
    private const string Adapter = "Fares Platform/Weather Feed Adapter";
    private const string Vendor = "Weather Vendor";

    private static string Fx(string name) => Path.Combine(AppContext.BaseDirectory, "Fixtures", "designc", name);

    private static Task<Handover> LoadAsync(string dir) => new DesigncHandoverReader().LoadAsync(dir, S2Config.Default, CancellationToken.None);

    private static JsonObject Element(string id, string? code)
    {
        var e = new JsonObject { ["id"] = id, ["name"] = id, ["kind"] = code is null ? "system" : "component", ["risk"] = "low" };
        if (code is not null) e["code"] = new JsonArray(code);
        return e;
    }

    /// A handover dir holding the example's three ends (the vendor external, without code) and the pinned example as relationships.json.
    private static string Dir(Action<JsonNode>? edit = null, bool withKey = true, bool freeze = true)
    {
        var rels = JsonNode.Parse(File.ReadAllText(Fx("handover-relationships.json")))!;
        edit?.Invoke(rels);
        var elementsJson = new JsonObject
        {
            ["schema"] = "designc.handover.elements/1",
            ["elements"] = new JsonArray(Element(Pricing, "src/pricing/**"), Element(Adapter, "src/weather/**"), Element(Vendor, null)),
            ["relationships"] = new JsonArray(new JsonObject { ["from"] = Pricing, ["to"] = Adapter }),
        }.ToJsonString();
        var relsJson = rels.ToJsonString();
        var dir = Directory.CreateTempSubdirectory("rels-handover").FullName;
        File.WriteAllText(Path.Combine(dir, "elements.json"), elementsJson);
        File.WriteAllText(Path.Combine(dir, "relationships.json"), relsJson);
        var yaml = "id: 20270101-rel\nelements: \"elements.json\"\n" + (withKey ? "relationships: \"relationships.json\"\n" : "") + "files:\n"
            + $"  - {{ path: \"elements.json\", hash: \"{DesigncHandoverReader.Hash16(elementsJson)}\" }}\n"
            + (freeze ? $"  - {{ path: \"relationships.json\", hash: \"{DesigncHandoverReader.Hash16(relsJson)}\" }}\n" : "");
        File.WriteAllText(Path.Combine(dir, "handover.yaml"), yaml);
        return dir;
    }

    private static async Task<string> RefusedAsync(string dir) => (await Assert.ThrowsAsync<FactoryRejectedException>(() => LoadAsync(dir))).Message;

    private static string Prop(RelationshipDesign r, string name) => r.Properties.Single(p => p.Item1 == name).Item2;

    [Fact]
    public void The_pinned_schema_and_example_agree_on_the_schema_id()
    {
        var schema = JsonNode.Parse(File.ReadAllText(Fx("handover-relationships.schema.json")))!;
        Assert.Equal("designc.handover.relationships/1", JsonNode.Parse(File.ReadAllText(Fx("handover-relationships.json")))!["schema"]!.GetValue<string>());
        Assert.Equal("designc.handover.relationships/1", schema["$id"]!.GetValue<string>());
        Assert.Equal("designc.handover.relationships/1", schema["properties"]!["schema"]!["const"]!.GetValue<string>());
    }

    [Fact]
    public async Task The_contract_example_is_readable_with_an_external_end_and_numbers_kept_as_numbers()
    {
        var rels = (await LoadAsync(Dir())).RelationshipDesigns;
        Assert.Equal(3, rels.Length);
        var forecasts = rels.Single(r => r.Label == "Fetches forecasts");
        Assert.Equal((Adapter, Vendor), (forecasts.From, forecasts.To));
        Assert.Equal("\"backoff\"", Prop(forecasts, "d.retry"));
        Assert.Equal("3", Prop(forecasts, "d.retry.max"));
        Assert.Equal("2000", Prop(forecasts, "d.timeout"));
        Assert.Equal(["d.interaction", "d.retry", "d.retry.max", "d.timeout", "d.why"], forecasts.Properties.Select(p => p.Item1));
    }

    [Fact]
    public async Task Without_the_key_there_are_no_relationship_designs() => Assert.Empty((await LoadAsync(Dir(withKey: false))).RelationshipDesigns);

    [Fact]
    public async Task Another_schema_is_refused() =>
        Assert.Contains("designc.handover.relationships/1", await RefusedAsync(Dir(r => r["schema"] = "designc.handover.relationships/2")));

    [Fact]
    public async Task An_end_not_in_elements_json_is_refused() =>
        Assert.Contains("'Nope'", await RefusedAsync(Dir(r => r["relationships"]![1]!["to"] = "Nope")));

    [Fact]
    public async Task An_entry_with_no_properties_is_refused() =>
        Assert.Contains("no properties", await RefusedAsync(Dir(r => r["relationships"]![2]!["properties"] = new JsonObject())));

    [Fact]
    public async Task An_unfrozen_relationships_file_is_refused() =>
        Assert.Contains("relationships.json", await RefusedAsync(Dir(freeze: false)));

    [Fact]
    public async Task An_unknown_design_property_is_carried()
    {
        var rels = (await LoadAsync(Dir(r => r["relationships"]![2]!["properties"]!["d.cache.ttl"] = 60))).RelationshipDesigns;
        Assert.Equal("60", Prop(rels.Single(r => r.Label == "Fetches warnings"), "d.cache.ttl"));
    }

    [Fact]
    public async Task The_allowed_edges_are_the_same_with_and_without_the_file()
    {
        var with = await LoadAsync(Dir());
        var without = await LoadAsync(Dir(withKey: false));
        Assert.Equal(without.Relationships, with.Relationships);
        Assert.NotEmpty(with.Relationships);
    }

    [Fact]
    public async Task The_designs_survive_the_frozen_handover_json()
    {
        var h = await LoadAsync(Dir());
        Assert.Equal(h.RelationshipDesigns, FactoryCore.ParseHandover(FactoryCore.HandoverJson(h)).RelationshipDesigns);
    }

    private static PlannedTask Task(params string[] elements) =>
        new(TaskId.NewTaskId("T-1"), "title", "instructions", FactoryCore.ToList(elements.Select(ElementId.NewElementId)), FactoryCore.ToList<PathPattern>([]),
            FactoryCore.ToList<PathPattern>([]), FactoryCore.ToList<TaskId>([]), FactoryCore.ToList<DecisionId>([]), FactoryCore.ToList<VerifyEntry>([]),
            Microsoft.FSharp.Core.FSharpOption<string>.None);

    [Fact]
    public async Task The_calling_tasks_brief_shows_the_values_and_a_brief_without_the_file_is_unchanged()
    {
        var with = await LoadAsync(Dir());
        var brief = Factory.S2.Teams.Briefs.Task(with, Task(Adapter), [], null, null, null).Text;
        Assert.Contains("## Relationships the design has already decided", brief);
        Assert.Contains("- This element calls `Weather Vendor` (\"Fetches forecasts\"): interaction sync; retry backoff; at most 3 retries after the first attempt; timeout 2000 ms", brief);
        Assert.Contains("  Why: The vendor is slow at peak times.", brief);
        Assert.True(brief.IndexOf("Bound decisions", StringComparison.Ordinal) < brief.IndexOf("## Relationships the design", StringComparison.Ordinal));

        var without = await LoadAsync(Dir(withKey: false));
        var plain = Factory.S2.Teams.Briefs.Task(without, Task(Adapter), [], null, null, null).Text;
        Assert.DoesNotContain("Relationships the design", plain);
        var section = RelationshipBrief.section(with, FactoryCore.ToList([Adapter])).Value;
        Assert.Equal(plain, brief.Replace(Environment.NewLine + section, ""));
    }
}
