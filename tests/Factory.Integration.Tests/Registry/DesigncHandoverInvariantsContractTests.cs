using System.Text.Json.Nodes;
using Factory.Core;
using Factory.Harness.Registry;
using Xunit;

namespace Factory.Integration.Tests.Registry;

/// The reader's half of designc's `designc.handover.invariants/1` (IC3): invariants.json becomes Handover.Invariants, checked against
/// elements.json. The rule menu is closed: an unknown rule kind is refused, never read as free text.
public class DesigncHandoverInvariantsContractTests
{
    private static string Fx(string name) => Path.Combine(AppContext.BaseDirectory, "Fixtures", "designc", name);

    private static Task<Handover> LoadAsync(string dir) => new DesigncHandoverReader().LoadAsync(dir, S2Config.Default, CancellationToken.None);

    /// A handover dir with two elements and the pinned example as invariants.json.
    private static string Dir(Action<JsonNode>? edit = null, bool withKey = true, bool freeze = true)
    {
        var inv = JsonNode.Parse(File.ReadAllText(Fx("handover-invariants.json")))!;
        edit?.Invoke(inv);
        var elementsJson = new JsonObject
        {
            ["schema"] = "designc.handover.elements/1",
            ["elements"] = new JsonArray(
                new JsonObject { ["id"] = "S/Api", ["name"] = "Api", ["kind"] = "component", ["code"] = new JsonArray("api/**"), ["risk"] = "low" },
                new JsonObject { ["id"] = "S/Web", ["name"] = "Web", ["kind"] = "component", ["code"] = new JsonArray("web/**"), ["risk"] = "low" },
                new JsonObject { ["id"] = "S/Person", ["name"] = "Person", ["kind"] = "person" }), // no code: not an ElementSpec, still an element of the model
        }.ToJsonString();
        var invJson = inv.ToJsonString();
        var dir = Directory.CreateTempSubdirectory("inv-handover").FullName;
        File.WriteAllText(Path.Combine(dir, "elements.json"), elementsJson);
        File.WriteAllText(Path.Combine(dir, "invariants.json"), invJson);
        var yaml = "id: 20261229-inv\nelements: \"elements.json\"\n" + (withKey ? "invariants: \"invariants.json\"\n" : "") + "files:\n"
            + $"  - {{ path: \"elements.json\", hash: \"{DesigncHandoverReader.Hash16(elementsJson)}\" }}\n"
            + (freeze ? $"  - {{ path: \"invariants.json\", hash: \"{DesigncHandoverReader.Hash16(invJson)}\" }}\n" : "");
        File.WriteAllText(Path.Combine(dir, "handover.yaml"), yaml);
        return dir;
    }

    private static async Task<string> RefusedAsync(string dir) => (await Assert.ThrowsAsync<FactoryRejectedException>(() => LoadAsync(dir))).Message;

    [Fact]
    public void The_pinned_schema_and_example_agree_on_the_schema_id()
    {
        var schema = JsonNode.Parse(File.ReadAllText(Fx("handover-invariants.schema.json")))!;
        Assert.Equal("designc.handover.invariants/1", JsonNode.Parse(File.ReadAllText(Fx("handover-invariants.json")))!["schema"]!.GetValue<string>());
        Assert.Equal("designc.handover.invariants/1", schema["properties"]!["schema"]!["const"]!.GetValue<string>());
    }

    [Fact]
    public async Task The_contract_example_is_readable()
    {
        var invariants = (await LoadAsync(Dir())).Invariants.ToArray();
        Assert.Equal(["INV-003", "INV-004"], invariants.Select(i => i.Id));
        Assert.True(invariants[0].Severity.IsHard);
        Assert.Empty(invariants[0].Scope);
        Assert.True(invariants[1].Severity.IsSoft);
        Assert.Equal(["S/Web"], invariants[1].Scope.Select(s => s.Value));
        Assert.Equal(InvariantRule.StructuredLogging, invariants[0].Rule);
        Assert.Contains("Pass a constant message", invariants[0].Fix);
    }

    [Fact]
    public async Task Without_the_key_there_are_no_invariants() => Assert.Empty((await LoadAsync(Dir(withKey: false))).Invariants);

    [Fact]
    public async Task An_unknown_rule_kind_is_refused_because_the_menu_is_closed() =>
        Assert.Contains("rule 'no-eval' is not on the menu (structured-logging)", await RefusedAsync(Dir(d => d["invariants"]![0]!["rule"] = "no-eval")));

    [Fact]
    public async Task A_bad_severity_a_duplicate_id_and_an_unknown_scope_are_refused()
    {
        Assert.Contains("severity 'medium' is not hard or soft", await RefusedAsync(Dir(d => d["invariants"]![0]!["severity"] = "medium")));
        Assert.Contains("'INV-003' is listed twice", await RefusedAsync(Dir(d => d["invariants"]![1]!["id"] = "INV-003")));
        Assert.Contains("scope 'S/Nope' is not an element", await RefusedAsync(Dir(d => d["invariants"]![1]!["scope"] = new JsonArray("S/Nope"))));
    }

    [Fact]
    public async Task Another_schema_is_refused() =>
        Assert.Contains("designc.handover.invariants/1", await RefusedAsync(Dir(d => d["schema"] = "designc.handover.invariants/2")));

    [Fact]
    public async Task An_unfrozen_invariants_file_is_refused() =>
        Assert.Contains("invariants.json", await RefusedAsync(Dir(freeze: false)));

    [Fact]
    public async Task A_scope_may_name_any_element_of_the_model_even_one_without_code() =>
        Assert.Equal(["S/Person"], (await LoadAsync(Dir(d => d["invariants"]![1]!["scope"] = new JsonArray("S/Person")))).Invariants.ToArray()[1].Scope.Select(s => s.Value));

    [Fact]
    public async Task An_empty_why_or_fix_is_accepted_because_the_schema_has_no_minimum()
    {
        var read = (await LoadAsync(Dir(d => { d["invariants"]![0]!["why"] = ""; d["invariants"]![0]!["fix"] = ""; }))).Invariants.Head;
        Assert.Equal("", read.Why);
        Assert.Contains("'id' must be a non-empty string", await RefusedAsync(Dir(d => d["invariants"]![0]!["id"] = "")));
    }

    [Theory]
    [InlineData("id")]
    [InlineData("why")]
    [InlineData("fix")]
    [InlineData("severity")]
    [InlineData("rule")]
    public async Task A_null_required_string_is_refused_naming_the_field(string field) =>
        Assert.Contains($"'{field}' must be a", await RefusedAsync(Dir(d => d["invariants"]![0]![field] = null)));
}
