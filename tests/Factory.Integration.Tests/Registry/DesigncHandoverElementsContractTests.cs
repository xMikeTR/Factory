using Factory.Core;
using Factory.Harness.Registry;
using Xunit;
using FactoryCore = global::Factory.Core.Core;

namespace Factory.Integration.Tests.Registry;

/// designc owns the handover's elements.json (its docs/handover-elements.schema.json); Fixtures/designc holds a
/// copy of its example. If this fails, designc changed the contract: conform here and refresh the copy.
public class DesigncHandoverElementsContractTests
{
    private static async Task<Handover> LoadExample(string fixture = "handover-elements.json")
    {
        var dir = Path.Combine(Path.GetTempPath(), "s2-elements-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var text = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "Fixtures", "designc", fixture));
        await File.WriteAllTextAsync(Path.Combine(dir, "elements.json"), text);
        await File.WriteAllTextAsync(Path.Combine(dir, "handover.yaml"),
            $"id: 20261011-contract\nelements: \"elements.json\"\nfiles:\n  - {{ path: \"elements.json\", hash: {DesigncHandoverReader.Hash16(text)} }}\n");
        return await new DesigncHandoverReader().LoadAsync(dir, S2Config.Default, CancellationToken.None);
    }

    private const string ShopYaml = "openapi: 3.0.3\ninfo: { title: Shop, version: \"1\" }\npaths:\n  /orders:\n    get:\n      operationId: listOrders\n      responses:\n        \"200\": { description: ok }\n";

    /// The /3 example with `contracts/openapi/shop.yaml` frozen and listed in contracts_api; `mutate` edits the elements text first.
    internal static async Task<Handover> LoadElements3(Func<string, string>? mutate = null, string contractsApi = "[\"contracts/openapi/shop.yaml\"]")
    {
        var dir = Path.Combine(Path.GetTempPath(), "s2-elements3-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(dir, "contracts", "openapi"));
        var text = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "Fixtures", "designc", "handover-elements-3.json"));
        text = mutate?.Invoke(text) ?? text;
        await File.WriteAllTextAsync(Path.Combine(dir, "elements.json"), text);
        await File.WriteAllTextAsync(Path.Combine(dir, "contracts", "openapi", "shop.yaml"), ShopYaml);
        await File.WriteAllTextAsync(Path.Combine(dir, "handover.yaml"),
            $"id: 20261120-elements3\nelements: \"elements.json\"\ncontracts_api: {contractsApi}\nfiles:\n  - {{ path: \"elements.json\", hash: {DesigncHandoverReader.Hash16(text)} }}\n" +
            $"  - {{ path: \"contracts/openapi/shop.yaml\", hash: {DesigncHandoverReader.Hash16(ShopYaml)} }}\n");
        return await new DesigncHandoverReader().LoadAsync(dir, S2Config.Default, CancellationToken.None);
    }

    [Fact]
    public async Task Elements_3_fixture_and_schema_are_pinned_at_version_3()
    {
        var dir = Path.Combine(AppContext.BaseDirectory, "Fixtures", "designc");
        using var fixture = System.Text.Json.JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(dir, "handover-elements-3.json")));
        using var schema = System.Text.Json.JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(dir, "handover-elements-3.schema.json")));
        Assert.Equal("designc.handover.elements/3", fixture.RootElement.GetProperty("schema").GetString());
        Assert.Equal("designc.handover.elements/3", schema.RootElement.GetProperty("$id").GetString());
        Assert.Equal("designc.handover.elements/3", schema.RootElement.GetProperty("properties").GetProperty("schema").GetProperty("const").GetString());
    }

    [Fact]
    public async Task Elements_3_interfaces_are_read_in_file_order_with_contract_texts_and_reserved_paths()
    {
        var h = await LoadElements3();
        Assert.Equal(
            [("Shop/Web", "calls", "operation", "listOrders"), ("Shop/Api", "publishes", "event", "orders/OrderPlaced"),
             ("Shop/Api", "serves", "operation", "listOrders"), ("Shop/Mail", "consumes", "event", "orders/OrderPlaced")],
            h.Interfaces.Select(i => (i.Element, i.Role, i.Kind, i.Id)));
        var calls = h.Interfaces.Single(i => i.Role == "calls");
        var serves = h.Interfaces.Single(i => i.Role == "serves");
        Assert.Equal(calls.Version, serves.Version);
        Assert.Equal("contracts/openapi/shop.yaml", serves.File.Value);
        Assert.Equal(("GET", "/orders"), (serves.Method.Value, serves.Path.Value));
        Assert.Equal([("Shop/Web", true), ("Shop/Api", false)], h.Elements.Select(e => (e.Id.Value, e.InScope)));
        Assert.Contains("tests/acceptance/**", h.ProtectedPaths.Select(p => p.Value));
        var text = Assert.Single(h.ApiContractTexts);
        Assert.Equal(("contracts/openapi/shop.yaml", ShopYaml, DesigncHandoverReader.Sha256(ShopYaml)), (text.Path, text.Text, text.Sha256));
        var back = FactoryCore.ParseHandover(FactoryCore.HandoverJson(h));
        Assert.Equal(h.Interfaces, back.Interfaces);
        Assert.Equal(h.ApiContractTexts, back.ApiContractTexts);
    }

    [Fact]
    public async Task Code_backed_elements_and_in_scope_containers_without_code_become_the_handovers_elements()
    {
        var h = await LoadExample();
        Assert.Equal(
            [("Bookings/Bookings API", "Bookings API", RiskLevel.Medium, new[] { "src/Api/**", "src/Shared" }),
             ("Bookings/Bookings API/Fares", "Fares", RiskLevel.High, new[] { "src/Api/Fares/**" }),
             // L7: designc gives a component with no d.code of its own its container's code and risk (code_from names the container).
             ("Bookings/Bookings API/Rates", "Rates", RiskLevel.Medium, new[] { "src/Api/**", "src/Shared" }),
             // No code: carried so the preflight can name it (L6a); the person has no buildable kind and is left out.
             ("Bookings/Bookings DB", "Bookings DB", RiskLevel.Low, Array.Empty<string>())],
            h.Elements.Select(e => (e.Id.Value, e.Name, e.Risk, e.CodeAreas.Select(p => p.Value).ToArray())));
    }

    [Fact]
    public async Task Only_relationships_between_carried_elements_are_kept()
    {
        // One example relationship touches the person (not carried); the other joins the API and the DB.
        var r = Assert.Single((await LoadExample()).Relationships);
        Assert.Equal(("Bookings/Bookings API", "Bookings/Bookings DB"), (r.From.Value, r.To.Value));
    }

    [Fact]
    public async Task Events_are_the_event_vocabulary()
    {
        Assert.Equal(["BookingRequested", "BookingSaved", "BookingPriced"], (await LoadExample()).EventVocabulary);
    }

    [Fact]
    public async Task Item_handover_reserved_paths_are_protected_paths()
    {
        var h = await LoadExample("handover-elements-2.json");
        Assert.Contains("tests/acceptance/**", h.ProtectedPaths.Select(p => p.Value));
    }

    [Fact]
    public async Task Item_handover_carries_out_of_scope_elements_as_context_and_design_handovers_are_all_in_scope()
    {
        var item = await LoadExample("handover-elements-2.json");
        Assert.Equal(
            [("Bookings/Bookings API", true), ("Bookings/Mail", false)],
            item.Elements.Select(e => (e.Id.Value, e.InScope)));
        Assert.All((await LoadExample()).Elements, e => Assert.True(e.InScope));
    }

    [Fact]
    public async Task Frozen_design_tokens_are_carried_as_text_and_a_handover_without_them_has_none()
    {
        var dir = Path.Combine(Path.GetTempPath(), "s2-tokens-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(dir, "design-tokens"));
        var elements = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "Fixtures", "designc", "handover-elements.json"));
        const string tokens = "{ \"font\": { \"size\": { \"body\": { \"$value\": \"16px\", \"$type\": \"dimension\" } } } }";
        await File.WriteAllTextAsync(Path.Combine(dir, "elements.json"), elements);
        await File.WriteAllTextAsync(Path.Combine(dir, "design-tokens", "tokens.json"), tokens);
        await File.WriteAllTextAsync(Path.Combine(dir, "handover.yaml"),
            "id: 20261013-tokens\nelements: \"elements.json\"\ntokens: \"design-tokens/tokens.json\"\nfiles:\n" +
            $"  - {{ path: \"elements.json\", hash: {DesigncHandoverReader.Hash16(elements)} }}\n" +
            $"  - {{ path: \"design-tokens/tokens.json\", hash: {DesigncHandoverReader.Hash16(tokens)} }}\n");

        var h = await new DesigncHandoverReader().LoadAsync(dir, S2Config.Default, CancellationToken.None);

        Assert.Equal(tokens, h.DesignTokens.Value);
        Assert.Equal(tokens, FactoryCore.ParseHandover(FactoryCore.HandoverJson(h)).DesignTokens.Value); // survives the run-dir copy
        Assert.True(Microsoft.FSharp.Core.FSharpOption<string>.get_IsNone((await LoadExample()).DesignTokens));
    }

    [Fact]
    public async Task Frozen_acceptance_specs_are_read_with_their_hash_and_a_handover_without_specs_has_none()
    {
        var dir = Path.Combine(Path.GetTempPath(), "s2-specs-" + Guid.NewGuid().ToString("N"));
        var specPath = "tests/acceptance/bookings-api/AC-1.spec.ts";
        Directory.CreateDirectory(Path.Combine(dir, "tests", "acceptance", "bookings-api"));
        var elements = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "Fixtures", "designc", "handover-elements-2.json"));
        await File.WriteAllTextAsync(Path.Combine(dir, "elements.json"), elements);
        await File.WriteAllTextAsync(Path.Combine(dir, specPath), "// GENERATED\n");
        await File.WriteAllTextAsync(Path.Combine(dir, "handover.yaml"),
            "id: 20261013-specs\nelements: \"elements.json\"\n" +
            $"specs: [\"{specPath}\"]\nfiles:\n  - {{ path: \"elements.json\", hash: {DesigncHandoverReader.Hash16(elements)} }}\n" +
            $"  - {{ path: \"{specPath}\", hash: {DesigncHandoverReader.Hash16("// GENERATED\n")} }}\n");

        var h = await new DesigncHandoverReader().LoadAsync(dir, S2Config.Default, CancellationToken.None);

        var spec = Assert.Single(h.AcceptanceSpecs);
        Assert.Equal((specPath, DesigncHandoverReader.Hash16("// GENERATED\n")), (spec.Path, spec.Hash));
        Assert.Empty((await LoadExample()).AcceptanceSpecs);
    }

    [Fact]
    public async Task Design_version_acceptance_criteria_and_loop_specs_are_carried_and_a_loop_spec_must_be_frozen()
    {
        var dir = Path.Combine(Path.GetTempPath(), "s2-loop-" + Guid.NewGuid().ToString("N"));
        var spec = "tests/acceptance/bookings-api/AC-1.spec.ts";
        Directory.CreateDirectory(Path.Combine(dir, "tests", "acceptance", "bookings-api"));
        Directory.CreateDirectory(Path.Combine(dir, "acceptance"));
        var elements = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "Fixtures", "designc", "handover-elements-2.json"));
        const string criterion = "id: AC-1\nrequirement: DEMO-1\nelement: \"Bookings/Bookings API\"\nstates: [ready]\n";
        await File.WriteAllTextAsync(Path.Combine(dir, "elements.json"), elements);
        await File.WriteAllTextAsync(Path.Combine(dir, "acceptance", "AC-1.yaml"), criterion);
        await File.WriteAllTextAsync(Path.Combine(dir, spec), "// GENERATED\n");
        string Manifest(string loop) =>
            "id: 20261013-loop\nelements: \"elements.json\"\ndesign_version: r-abc123\nacceptance: [\"AC-1\"]\n" +
            $"specs: [\"{spec}\"]\nloop_specs: [{loop}]\nfiles:\n  - {{ path: \"elements.json\", hash: {DesigncHandoverReader.Hash16(elements)} }}\n" +
            $"  - {{ path: \"acceptance/AC-1.yaml\", hash: {DesigncHandoverReader.Hash16(criterion)} }}\n" +
            $"  - {{ path: \"{spec}\", hash: {DesigncHandoverReader.Hash16("// GENERATED\n")} }}\n";
        await File.WriteAllTextAsync(Path.Combine(dir, "handover.yaml"), Manifest($"\"{spec}\""));

        var h = await new DesigncHandoverReader().LoadAsync(dir, S2Config.Default, CancellationToken.None);

        Assert.Equal("r-abc123", h.DesignVersion.Value);
        var c = Assert.Single(h.AcceptanceCriteria);
        Assert.Equal(("AC-1", "Bookings/Bookings API", criterion), (c.Id, c.Element, c.Text));
        Assert.Equal([spec], h.LoopSpecs);
        var back = FactoryCore.ParseHandover(FactoryCore.HandoverJson(h));
        Assert.Equal("r-abc123", back.DesignVersion.Value);
        Assert.Equal([spec], back.LoopSpecs);
        Assert.Equal("AC-1", back.AcceptanceCriteria.Single().Id);

        await File.WriteAllTextAsync(Path.Combine(dir, "handover.yaml"), Manifest("\"tests/acceptance/other.spec.ts\""));
        await Assert.ThrowsAnyAsync<Exception>(() => new DesigncHandoverReader().LoadAsync(dir, S2Config.Default, CancellationToken.None));
    }

    [Fact]
    public async Task References_are_carried_as_key_and_kind_and_a_malformed_one_is_refused()
    {
        var dir = Path.Combine(Path.GetTempPath(), "s2-refs-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var elements = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "Fixtures", "designc", "handover-elements-2.json"));
        await File.WriteAllTextAsync(Path.Combine(dir, "elements.json"), elements);
        string Manifest(string refs) =>
            $"id: 20261019-refs\nelements: \"elements.json\"\nreferences: {refs}\nfiles:\n  - {{ path: \"elements.json\", hash: {DesigncHandoverReader.Hash16(elements)} }}\n";
        await File.WriteAllTextAsync(Path.Combine(dir, "handover.yaml"), Manifest("[{ key: wpf, kind: legacy }]"));

        var h = await new DesigncHandoverReader().LoadAsync(dir, S2Config.Default, CancellationToken.None);

        var r = Assert.Single(h.References);
        Assert.Equal(("wpf", "legacy"), (r.Key, r.Kind));
        Assert.Equal("wpf", FactoryCore.ParseHandover(FactoryCore.HandoverJson(h)).References.Single().Key);
        Assert.Empty((await LoadExample()).References);

        await File.WriteAllTextAsync(Path.Combine(dir, "handover.yaml"), Manifest("[{ kind: legacy }]"));
        await Assert.ThrowsAnyAsync<Exception>(() => new DesigncHandoverReader().LoadAsync(dir, S2Config.Default, CancellationToken.None));
    }

    private static async Task<Handover> LoadWithContracts(string contractsYaml, string agentsJson, string? policyText = "name: booking-bot\n")
    {
        var dir = Path.Combine(Path.GetTempPath(), "s2-contracts-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(dir, "contracts"));
        var elements = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "Fixtures", "designc", "handover-elements-2.json"));
        await File.WriteAllTextAsync(Path.Combine(dir, "elements.json"), elements);
        await File.WriteAllTextAsync(Path.Combine(dir, "agents.json"), agentsJson);
        var files = $"  - {{ path: \"elements.json\", hash: {DesigncHandoverReader.Hash16(elements)} }}\n  - {{ path: \"agents.json\", hash: {DesigncHandoverReader.Hash16(agentsJson)} }}\n";
        if (policyText is not null)
        {
            await File.WriteAllTextAsync(Path.Combine(dir, "contracts", "booking-bot.yaml"), policyText);
            files += $"  - {{ path: \"contracts/booking-bot.yaml\", hash: {DesigncHandoverReader.Hash16(policyText)} }}\n";
        }
        await File.WriteAllTextAsync(Path.Combine(dir, "handover.yaml"),
            $"id: 20261019-contracts\nelements: \"elements.json\"\nagents: \"agents.json\"\n{contractsYaml}files:\n{files}");
        return await new DesigncHandoverReader().LoadAsync(dir, S2Config.Default, CancellationToken.None);
    }

    private const string TwoAgents = "{\"schema\":\"designc.handover.agents/1\",\"agents\":[{\"id\":\"Q/Booking Bot\",\"name\":\"Booking Bot\",\"autonomy\":\"approve-writes\",\"tools\":[]},{\"id\":\"Q/Plain\",\"name\":\"Plain\",\"autonomy\":\"suggest\",\"tools\":[]}]}";

    [Fact]
    public async Task Contracts_are_read_and_a_suggest_agent_needs_none()
    {
        var h = await LoadWithContracts("contracts: {\"result\":\"contracts/result.json\",\"agents\":{\"Q/Booking Bot\":\"contracts/booking-bot.yaml\"},\"uncontracted\":[]}\n", TwoAgents);
        var c = Assert.Single(h.Contracts);
        Assert.Equal(("Q/Booking Bot", "contracts/booking-bot.yaml"), (c.Agent, c.Policy));
        Assert.Empty(h.Uncovered);
        Assert.Equal("Q/Booking Bot", FactoryCore.ParseHandover(FactoryCore.HandoverJson(h)).Contracts.Single().Agent); // survives the run-dir copy
    }

    [Fact]
    public async Task An_agent_with_no_contract_is_uncovered_unless_listed_uncontracted_and_old_handovers_load()
    {
        var none = await LoadWithContracts("", TwoAgents, null);
        Assert.Equal(["Q/Booking Bot"], none.Uncovered);
        Assert.Empty(none.Contracts);
        var listed = await LoadWithContracts("contracts: {\"uncontracted\":[\"Q/Booking Bot\"],\"agents\":{}}\n", TwoAgents, null);
        Assert.Empty(listed.Uncovered);
        Assert.Empty((await LoadExample()).Uncovered); // no agents.json: nothing to judge
    }

    [Fact]
    public async Task A_policy_that_is_not_a_frozen_file_is_refused()
    {
        await Assert.ThrowsAnyAsync<Exception>(() => LoadWithContracts("contracts: {\"agents\":{\"Q/Booking Bot\":\"contracts/other.yaml\"}}\n", TwoAgents));
    }

    [Theory]
    [InlineData("off", false, false)]
    [InlineData("warn", false, true)]
    [InlineData(null, false, true)]
    [InlineData("require", true, false)]
    public async Task FACTORY_CONTRACTS_decides_between_silence_a_warning_and_a_refusal(string? mode, bool refuses, bool warns)
    {
        var h = await LoadWithContracts("", TwoAgents, null);
        var w = new StringWriter();
        if (refuses) Assert.Throws<FactoryRejectedException>(() => Factory.S2.CliOptions.RequireContracts(h, mode, w));
        else Factory.S2.CliOptions.RequireContracts(h, mode, w);
        Assert.Equal(warns, w.ToString().Contains("Q/Booking Bot"));
    }

    [Fact]
    public async Task Require_passes_when_every_agent_is_covered()
    {
        var h = await LoadWithContracts("contracts: {\"agents\":{\"Q/Booking Bot\":\"contracts/booking-bot.yaml\"}}\n", TwoAgents);
        Factory.S2.CliOptions.RequireContracts(h, "require", new StringWriter());
    }

    private const string Why = "save is optimistic, retry on 409; chosen by the user";

    [Fact]
    public async Task An_element_why_is_read_survives_the_frozen_handover_and_is_absent_when_not_declared()
    {
        var h = await LoadElements3(ReplaceFirst);
        Assert.Equal(Why, h.Elements.First().Why.Value);
        Assert.All(h.Elements.Skip(1), e => Assert.True(Microsoft.FSharp.Core.FSharpOption<string>.get_IsNone(e.Why)));
        Assert.Equal(h.Elements.Select(e => e.Why), FactoryCore.ParseHandover(FactoryCore.HandoverJson(h)).Elements.Select(e => e.Why));
    }

    private static string ReplaceFirst(string t)
    {
        var at = t.IndexOf("\"risk\": \"low\",", StringComparison.Ordinal);
        return t.Insert(at, $"\"why\": \"{Why}\",\n      ");
    }

    private static PlannedTask Task(string id, ElementId[] elements) =>
        new(TaskId.NewTaskId(id), "title", "instructions", FactoryCore.ToList(elements), FactoryCore.ToList<PathPattern>([]), FactoryCore.ToList<PathPattern>([]),
            FactoryCore.ToList<TaskId>([]), FactoryCore.ToList<DecisionId>([]), FactoryCore.ToList<VerifyEntry>([]), Microsoft.FSharp.Core.FSharpOption<string>.None);

    [Fact]
    public async Task The_builder_brief_shows_an_elements_why_as_one_line_and_nothing_for_an_element_without_one()
    {
        var h = await LoadElements3(ReplaceFirst);
        var task = h.Elements.Take(2).Select(e => e.Id).ToArray();
        var brief = Factory.S2.Teams.Briefs.Task(h, Task("T-1", task), [], null, null, null).Text;
        Assert.Contains($"  Why: {Why}", brief);
        Assert.Single(brief.Split('\n'), l => l.TrimStart().StartsWith("Why: ", StringComparison.Ordinal));
    }

    private const string Gap1 = "an order total never goes negative";
    private const string Gap2 = "retries stop after five attempts";

    private static string WithGaps(string t)
    {
        var at = t.IndexOf("\"risk\": \"low\",", StringComparison.Ordinal);
        return t.Insert(at, $"\"gaps\": [{{\"intent\": \"{Gap1}\", \"missing\": \"no numeric range\"}}, {{\"intent\": \"{Gap2}\", \"missing\": \"no retry policy\"}}],\n      ");
    }

    [Fact]
    public async Task Element_gaps_are_read_survive_the_frozen_handover_and_are_empty_when_not_declared()
    {
        var h = await LoadElements3(WithGaps);
        Assert.Equal([(Gap1, "no numeric range"), (Gap2, "no retry policy")], h.Elements.First().Gaps.Select(g => (g.Intent, g.Missing)));
        Assert.All(h.Elements.Skip(1), e => Assert.Empty(e.Gaps));
        Assert.Equal(h.Elements.Select(e => e.Gaps), FactoryCore.ParseHandover(FactoryCore.HandoverJson(h)).Elements.Select(e => e.Gaps));
    }

    [Fact]
    public async Task The_builder_brief_shows_one_must_also_hold_line_per_gap_and_none_for_an_element_without()
    {
        var h = await LoadElements3(WithGaps);
        var task = h.Elements.Take(2).Select(e => e.Id).ToArray();
        var brief = Factory.S2.Teams.Briefs.Task(h, Task("T-1", task), [], null, null, null).Text;
        Assert.Contains($"  Must also hold (not in the model): {Gap1}", brief);
        Assert.Contains($"  Must also hold (not in the model): {Gap2}", brief);
        Assert.Equal(2, brief.Split('\n').Count(l => l.TrimStart().StartsWith("Must also hold", StringComparison.Ordinal)));
    }
}
