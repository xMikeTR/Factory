using System.Text.Json.Nodes;
using Factory.Core;
using Factory.Harness.Registry;
using Xunit;
using FactoryCore = Factory.Core.Core;

namespace Factory.Integration.Tests.Registry;

/// The reader's half of designc's `designc.handover.events/1`: events.json becomes Handover.EventContracts, checked against the
/// elements.json it was derived from (ends are elements, the version is the one on the event interfaces). Without the key the handover
/// is as it was.
public class DesigncHandoverEventsContractTests
{
    private static string Fx(string name) => Path.Combine(AppContext.BaseDirectory, "Fixtures", "designc", name);

    private static Task<Handover> LoadAsync(string dir) => new DesigncHandoverReader().LoadAsync(dir, S2Config.Default, CancellationToken.None);

    private static JsonObject Iface(string role, string from, string to, string name, string version) => new()
    {
        ["role"] = role, ["rel"] = new JsonObject { ["from"] = from, ["to"] = to }, ["kind"] = "event", ["id"] = $"orders/{name}",
        ["pack"] = "orders", ["name"] = name, ["fields"] = new JsonArray(new JsonObject { ["name"] = "orderId", ["type"] = "string" }), ["version"] = version,
    };

    private static JsonObject Element(string id, params JsonObject[] interfaces) => new()
    {
        ["id"] = id, ["name"] = id, ["kind"] = "component", ["risk"] = "low", ["code"] = new JsonArray($"src/{id.Replace('/', '_')}/**"),
        ["interfaces"] = new JsonArray(interfaces.Select(i => (JsonNode)i).ToArray()),
    };

    /// A handover dir with the pinned example as events.json and the four elements it names, carrying the interfaces with the example's versions.
    private static string Dir(Action<JsonNode>? edit = null, Action<JsonNode>? editElements = null, bool withKey = true, bool freeze = true)
    {
        var events = JsonNode.Parse(File.ReadAllText(Fx("handover-events.json")))!;
        var placed = events["events"]![0]!["version"]!.GetValue<string>();
        var pinged = events["events"]![1]!["version"]!.GetValue<string>();
        edit?.Invoke(events);
        var elements = new JsonObject
        {
            ["schema"] = "designc.handover.elements/3",
            ["elements"] = new JsonArray(
                Element("Shop/Web", Iface("publishes", "Shop/Web", "Shop/Api", "Pinged", pinged)),
                Element("Shop/Api", Iface("consumes", "Shop/Web", "Shop/Api", "Pinged", pinged), Iface("publishes", "Shop/Api", "Shop/Mail", "OrderPlaced", placed)),
                Element("Shop/Audit", Iface("consumes", "Shop/Api", "Shop/Audit", "OrderPlaced", placed)),
                Element("Shop/Mail", Iface("consumes", "Shop/Api", "Shop/Mail", "OrderPlaced", placed))),
            ["relationships"] = new JsonArray(
                new JsonObject { ["from"] = "Shop/Web", ["to"] = "Shop/Api" }, new JsonObject { ["from"] = "Shop/Api", ["to"] = "Shop/Mail" },
                new JsonObject { ["from"] = "Shop/Api", ["to"] = "Shop/Audit" }),
        };
        editElements?.Invoke(elements);
        var elementsJson = elements.ToJsonString();
        var eventsJson = events.ToJsonString();
        var dir = Directory.CreateTempSubdirectory("events-handover").FullName;
        File.WriteAllText(Path.Combine(dir, "elements.json"), elementsJson);
        File.WriteAllText(Path.Combine(dir, "events.json"), eventsJson);
        var yaml = "id: 20270101-ev\nelements: \"elements.json\"\n" + (withKey ? "events: \"events.json\"\n" : "") + "files:\n"
            + $"  - {{ path: \"elements.json\", hash: \"{DesigncHandoverReader.Hash16(elementsJson)}\" }}\n"
            + (freeze ? $"  - {{ path: \"events.json\", hash: \"{DesigncHandoverReader.Hash16(eventsJson)}\" }}\n" : "");
        File.WriteAllText(Path.Combine(dir, "handover.yaml"), yaml);
        return dir;
    }

    private static async Task<string> RefusedAsync(string dir) =>
        string.Join("\n", (await Assert.ThrowsAsync<FactoryRejectedException>(() => LoadAsync(dir))).Errors);

    [Fact]
    public void The_pinned_schema_and_example_agree_on_the_schema_id()
    {
        var schema = JsonNode.Parse(File.ReadAllText(Fx("handover-events.schema.json")))!;
        Assert.Equal("designc.handover.events/1", JsonNode.Parse(File.ReadAllText(Fx("handover-events.json")))!["schema"]!.GetValue<string>());
        Assert.Equal("designc.handover.events/1", schema["$id"]!.GetValue<string>());
        Assert.Equal("designc.handover.events/1", schema["properties"]!["schema"]!["const"]!.GetValue<string>());
    }

    [Fact]
    public async Task The_contract_example_is_readable_with_ends_fields_and_definitions()
    {
        var events = (await LoadAsync(Dir())).EventContracts;
        Assert.Equal(["OrderPlaced", "Pinged"], events.Select(e => e.EventName));
        var placed = events.First();
        Assert.Equal(["Shop/Api"], placed.Publishers);
        Assert.Equal(["Shop/Audit", "Shop/Mail"], placed.Consumers);
        Assert.Equal(["orderId", "total", "lines", "status", "customer"], placed.EventFields.Select(f => f.FieldName));
        Assert.Equal(["Line", "Money"], placed.Definitions.Select(d => d.DefinitionName));
    }

    [Fact]
    public async Task Without_the_key_there_are_no_event_contracts() => Assert.Empty((await LoadAsync(Dir(withKey: false))).EventContracts);

    [Fact]
    public async Task Another_schema_is_refused() =>
        Assert.Contains("designc.handover.events/1", await RefusedAsync(Dir(e => e["schema"] = "designc.handover.events/2")));

    [Fact]
    public async Task An_unfrozen_events_file_is_refused() => Assert.Contains("events.json", await RefusedAsync(Dir(freeze: false)));

    [Fact]
    public async Task A_publisher_that_is_not_an_element_is_refused() =>
        Assert.Contains("'Nope'", await RefusedAsync(Dir(e => e["events"]![0]!["publishers"] = new JsonArray("Nope"))));

    [Fact]
    public async Task A_version_that_is_not_the_interface_version_is_refused() =>
        Assert.Contains("version stale", await RefusedAsync(Dir(e => e["events"]![1]!["version"] = "stale")));

    [Fact]
    public async Task An_event_with_no_interface_in_elements_json_is_refused() =>
        Assert.Contains("no interface", await RefusedAsync(Dir(editElements: el => { el["elements"]![0]!["interfaces"] = new JsonArray(); el["elements"]![1]!["interfaces"]!.AsArray().RemoveAt(0); })));

    [Fact]
    public async Task A_field_of_no_known_form_is_refused() =>
        Assert.Contains("eventContracts[1]", await RefusedAsync(Dir(e => e["events"]![1]!["fields"]![0]!.AsObject().Remove("type"))));

    [Fact]
    public async Task The_contracts_survive_the_frozen_handover_json()
    {
        var h = await LoadAsync(Dir());
        Assert.Equal(h.EventContracts, FactoryCore.ParseHandover(FactoryCore.HandoverJson(h)).EventContracts);
    }

    [Fact]
    public async Task The_json_of_a_handover_without_events_has_no_event_key()
    {
        var h = await LoadAsync(Dir(withKey: false));
        Assert.DoesNotContain("eventContracts", FactoryCore.HandoverJson(h));
    }
}
