using System.Text.Json.Nodes;
using Factory.Core;
using Factory.Harness.Registry;
using Xunit;

namespace Factory.Integration.Tests.Registry;

/// The reader's half of designc's `designc.handover.acceptance-checks/1`: the key names a frozen file that says which cases of a UI criterion have an
/// assertion of their own. Fixtures/designc/handover-acceptance-checks.* are copies of designc docs at 73ad59f (PR 179); the final re-pin follows its merge.
public class DesigncHandoverAcceptanceChecksContractTests
{
    private static string Fx(string name) => Path.Combine(AppContext.BaseDirectory, "Fixtures", "designc", name);

    private static Task<Handover> Load(string dir) => new DesigncHandoverReader().LoadAsync(dir, S2Config.Default, CancellationToken.None);

    /// A handover dir with the pinned example as acceptance-checks.json. `key` is the manifest line (null: no key), `freeze` false leaves the file unlisted.
    private static string Dir(Action<JsonNode>? edit = null, string? key = "acceptance_checks: \"acceptance-checks.json\"", bool freeze = true, string? rawChecks = null)
    {
        var node = JsonNode.Parse(File.ReadAllText(Fx("handover-acceptance-checks.json")))!;
        edit?.Invoke(node);
        var checks = rawChecks ?? node.ToJsonString();
        var elements = new JsonObject { ["schema"] = "designc.handover.elements/1", ["elements"] = new JsonArray() }.ToJsonString();
        var dir = Directory.CreateTempSubdirectory("checks-handover").FullName;
        File.WriteAllText(Path.Combine(dir, "elements.json"), elements);
        File.WriteAllText(Path.Combine(dir, "acceptance-checks.json"), checks);
        var yaml = "id: 20261224-chk\nelements: \"elements.json\"\n" + (key is null ? "" : key + "\n") + "files:\n"
            + $"  - {{ path: \"elements.json\", hash: \"{DesigncHandoverReader.Hash16(elements)}\" }}\n"
            + (freeze ? $"  - {{ path: \"acceptance-checks.json\", hash: \"{DesigncHandoverReader.Hash16(checks)}\" }}\n" : "");
        File.WriteAllText(Path.Combine(dir, "handover.yaml"), yaml);
        return dir;
    }

    private static async Task<string> Refused(string dir) => (await Assert.ThrowsAsync<FactoryRejectedException>(() => Load(dir))).Message;

    [Fact]
    public void The_pinned_schema_and_example_agree_on_the_schema_id()
    {
        Assert.Equal("designc.handover.acceptance-checks/1", JsonNode.Parse(File.ReadAllText(Fx("handover-acceptance-checks.json")))!["schema"]!.GetValue<string>());
        Assert.Equal("designc.handover.acceptance-checks/1", JsonNode.Parse(File.ReadAllText(Fx("handover-acceptance-checks.schema.json")))!["$id"]!.GetValue<string>());
    }

    [Fact]
    public async Task The_pinned_example_is_read_with_its_unwritten_cases()
    {
        var h = await Load(Dir());
        var c = Assert.Single(h.AcceptanceChecks!.Value);
        Assert.Equal(("AC-ORD-1", "tests/acceptance/orders-orders-ui/AC-ORD-1.spec.ts"), (c.Criterion, c.Spec));
        Assert.Equal([("ready", 2), ("loading", 0), ("empty", 0), ("error", 0)], c.Cases.Select(k => (k.State, k.Assertions)));
        Assert.Equal(h.AcceptanceChecks, Core.Core.ParseHandover(Core.Core.HandoverJson(h)).AcceptanceChecks);
    }

    [Fact]
    public async Task Without_the_key_the_checks_are_unknown_not_empty()
    {
        Assert.Null((await Load(Dir(key: null))).AcceptanceChecks);
        Assert.DoesNotContain("acceptanceChecks", Core.Core.HandoverJson(await Load(Dir(key: null))));
    }

    [Fact]
    public async Task A_key_naming_a_file_that_is_not_frozen_is_an_error() =>
        Assert.Contains("acceptance_checks 'acceptance-checks.json' is not among the frozen files", await Refused(Dir(freeze: false)));

    [Fact]
    public async Task A_file_that_is_not_json_is_an_error() =>
        Assert.Contains("acceptance-checks.json: not valid JSON", await Refused(Dir(rawChecks: "{ nope")));

    [Fact]
    public async Task Another_schema_is_an_error() =>
        Assert.Contains("designc.handover.acceptance-checks/1", await Refused(Dir(n => n["schema"] = "designc.handover.acceptance-checks/2")));

    [Fact]
    public async Task A_case_without_its_assertion_count_is_an_error() =>
        Assert.Contains("without index, state, test and assertions", await Refused(Dir(n => ((JsonObject)n["criteria"]![0]!["cases"]![1]!).Remove("assertions"))));
}
