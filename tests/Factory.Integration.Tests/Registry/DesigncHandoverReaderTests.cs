using Factory.Core;
using Factory.Harness.Registry;
using Xunit;

namespace Factory.Integration.Tests.Registry;

public class DesigncHandoverReaderTests
{
    private static readonly S2Config Config = new(["registry/**", ".github/**", "scripts/verify/**"]);

    private static string FixtureCopy()
    {
        var dir = Path.Combine(Path.GetTempPath(), "s2-handover-" + Guid.NewGuid().ToString("N"));
        CopyDir(Path.Combine(AppContext.BaseDirectory, "Fixtures", "handover"), dir);
        return dir;
    }

    private static void CopyDir(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (var f in Directory.GetFiles(from)) File.Copy(f, Path.Combine(to, Path.GetFileName(f)));
        foreach (var d in Directory.GetDirectories(from)) CopyDir(d, Path.Combine(to, Path.GetFileName(d)));
    }

    private static Task<Handover> Load(string dir) => new DesigncHandoverReader().LoadAsync(dir, Config, CancellationToken.None);

    private static async Task<string> WithPropertyTests(string line)
    {
        var dir = FixtureCopy();
        var manifest = Path.Combine(dir, "handover.yaml");
        await File.WriteAllTextAsync(manifest, (await File.ReadAllTextAsync(manifest)).Replace("evals: {}\n", "evals: {}\n" + line + "\n"));
        return dir;
    }

    /// E1/E2: `property_tests: [...]` is one flow line after `p_tests`; old handovers have none.
    [Fact]
    public async Task A_property_tests_line_is_read_and_an_old_handover_has_none()
    {
        Assert.Empty((await Load(FixtureCopy())).PropertyTests);
        var h = await Load(await WithPropertyTests("property_tests: [{\"element\":\"Fares Platform/Bookings DB\",\"property\":\"idempotent\",\"operation\":\"createBooking\",\"key\":\"Idempotency-Key\"},{\"element\":\"Fares Platform/Escalation Worker\",\"property\":\"idempotent\",\"operation\":\"escalate\"}]"));
        Assert.Equal([("Fares Platform/Bookings DB", "idempotent", "createBooking", "Idempotency-Key"), ("Fares Platform/Escalation Worker", "idempotent", "escalate", null)],
            h.PropertyTests.Select(t => (t.Element, t.Property, t.Operation, t.Key is { } k ? k.Value : null)));
        var back = Core.Core.ParseHandover(Core.Core.HandoverJson(h));
        Assert.Equal(h.PropertyTests, back.PropertyTests);
    }

    /// `pobserve: [{spec, events, elements}]` is one flow line (designc docs/p-conformance.md); an old handover has none and reads as before.
    [Fact]
    public async Task A_pobserve_line_is_read_round_trips_and_an_old_handover_has_none()
    {
        Assert.Empty((await Load(FixtureCopy())).PObserve);
        var h = await Load(await WithPropertyTests("pobserve: [{\"spec\":\"NoLostUpdate\",\"events\":[\"eCommitted\"],\"elements\":[\"Fares Platform/Bookings DB\"]},{\"spec\":\"AuditOrder\",\"events\":[],\"elements\":[]}]"));
        Assert.Equal([("NoLostUpdate", ["eCommitted"], ["Fares Platform/Bookings DB"]), ("AuditOrder", [], [])],
            h.PObserve.Select(p => (p.Spec, p.Events.ToArray(), p.Elements.ToArray())));
        Assert.Equal(h.PObserve, Core.Core.ParseHandover(Core.Core.HandoverJson(h)).PObserve);
        Assert.DoesNotContain("pobserve", Core.Core.HandoverJson(await Load(FixtureCopy())));
    }

    [Theory]
    [InlineData("pobserve: [{\"spec\":\"No Lost; rm\",\"events\":[]}]")]
    [InlineData("pobserve: [{\"spec\":\"A\"},{\"spec\":\"A\"}]")]
    public async Task A_pobserve_spec_that_is_not_a_p_identifier_or_is_listed_twice_is_refused(string line) =>
        await Assert.ThrowsAsync<FactoryRejectedException>(async () => await Load(await WithPropertyTests(line)));

    /// Slice 3a: `retry` and `timeout` entries carry the arrow; an old reader ignored them, and the duplicate check looks at property and arrow too.
    [Fact]
    public async Task A_retry_and_a_timeout_entry_are_read_with_their_arrow_and_are_not_duplicates_of_each_other()
    {
        const string from = "Fares Platform/Bookings DB", to = "Fares Platform/Escalation Worker";
        var h = await Load(await WithPropertyTests("property_tests: [{\"element\":\"" + from + "\",\"property\":\"retry\",\"operation\":\"createBooking\",\"rel\":{\"from\":\"" + from + "\",\"to\":\"" + to + "\"},\"retries\":0},{\"element\":\"" + from + "\",\"property\":\"timeout\",\"operation\":\"createBooking\",\"rel\":{\"from\":\"" + from + "\",\"to\":\"" + to + "\"},\"timeout_ms\":300},{\"element\":\"" + from + "\",\"property\":\"circuit\",\"operation\":\"x\"}]"));
        Assert.Equal([("retry", 0, (int?)null), ("timeout", (int?)null, 300)],
            h.PropertyTests.Select(t => (t.Property, t.Retries is { } r ? (int?)r.Value : null, t.TimeoutMs is { } m ? (int?)m.Value : null)));
        Assert.All(h.PropertyTests, t => Assert.Equal(new[] { from, to }, new[] { t.Rel.Value.Item1, t.Rel.Value.Item2 }));
        Assert.Equal(h.PropertyTests, Core.Core.ParseHandover(Core.Core.HandoverJson(h)).PropertyTests);
    }

    [Theory]
    [InlineData("{\"element\":\"Fares Platform/Bookings DB\",\"property\":\"retry\",\"operation\":\"x\",\"rel\":{\"from\":\"Fares Platform/Bookings DB\",\"to\":\"Nope/Api\"},\"retries\":1}", "not between elements")]
    [InlineData("{\"element\":\"Fares Platform/Bookings DB\",\"property\":\"retry\",\"operation\":\"x\",\"retries\":1}", "needs rel")]
    [InlineData("{\"element\":\"Fares Platform/Bookings DB\",\"property\":\"timeout\",\"operation\":\"x\",\"rel\":{\"from\":\"Fares Platform/Bookings DB\",\"to\":\"Fares Platform/Escalation Worker\"},\"timeout_ms\":\"soon\"}", "whole number")]
    public async Task A_retry_or_timeout_entry_without_a_valid_arrow_or_number_is_refused(string entry, string why)
    {
        var e = await Assert.ThrowsAsync<FactoryRejectedException>(async () => await Load(await WithPropertyTests("property_tests: [" + entry + "]")));
        Assert.Contains(why, e.Message);
    }

    [Fact]
    public async Task The_same_retry_listed_twice_is_refused()
    {
        const string entry = "{\"element\":\"Fares Platform/Bookings DB\",\"property\":\"retry\",\"operation\":\"x\",\"rel\":{\"from\":\"Fares Platform/Bookings DB\",\"to\":\"Fares Platform/Escalation Worker\"},\"retries\":1}";
        var e = await Assert.ThrowsAsync<FactoryRejectedException>(async () => await Load(await WithPropertyTests("property_tests: [" + entry + "," + entry + "]")));
        Assert.Contains("listed twice", e.Message);
    }

    [Fact]
    public async Task A_property_test_for_an_unknown_element_or_a_bad_key_is_refused()
    {
        var unknown = await Assert.ThrowsAsync<FactoryRejectedException>(async () =>
            await Load(await WithPropertyTests("property_tests: [{\"element\":\"Nope/Api\",\"property\":\"idempotent\",\"operation\":\"x\"}]")));
        Assert.Contains("not an element", unknown.Message);
        var bad = await Assert.ThrowsAsync<FactoryRejectedException>(async () =>
            await Load(await WithPropertyTests("property_tests: [{\"element\":\"Fares Platform/Bookings DB\",\"property\":\"idempotent\",\"operation\":\"x\",\"key\":\"a b\"}]")));
        Assert.Contains("not a header name", bad.Message);
    }

    /// Designc copies scenarios/*.yaml into a handover (files: entry plus a `scenarios:` id list, `TODO` fitness entries included).
    /// The reader hashes it like any frozen file and ignores the list.
    [Fact]
    public async Task A_handover_with_scenarios_loads_and_a_changed_scenario_is_rejected()
    {
        var dir = FixtureCopy();
        const string scenario = "id: QAS-1\ntitle: Repo never written\nattribute: integrity\nfitness:\n  - \"TODO policy test\"\n";
        Directory.CreateDirectory(Path.Combine(dir, "scenarios"));
        await File.WriteAllTextAsync(Path.Combine(dir, "scenarios", "QAS-1.yaml"), scenario);
        var manifest = Path.Combine(dir, "handover.yaml");
        var text = await File.ReadAllTextAsync(manifest);
        text = text.Replace("evals: {}\n", "evals: {}\nscenarios: [\"QAS-1\"]\n")
            + $"  - {{ path: \"scenarios/QAS-1.yaml\", hash: {DesigncHandoverReader.Hash16(scenario)} }}\n";
        await File.WriteAllTextAsync(manifest, text);

        Assert.Equal("20261007-c4d072ba", (await Load(dir)).Id);

        await File.WriteAllTextAsync(Path.Combine(dir, "scenarios", "QAS-1.yaml"), scenario.Replace("TODO ", ""));
        await Assert.ThrowsAnyAsync<Exception>(() => Load(dir));
    }

    /// Designc writes a derived landing.json (designc.handover.landing/1) when a requirement has an approved landing: a manifest key `landing:`
    /// plus a files: entry. The reader hashes it like any frozen file and ignores the key.
    [Fact]
    public async Task A_handover_with_a_landing_loads_and_a_changed_landing_is_rejected()
    {
        var dir = FixtureCopy();
        const string landing = "{\n  \"schema\": \"designc.handover.landing/1\",\n  \"landings\": [\n    {\n      \"requirement\": \"RE-1\",\n      \"hash\": \"0f1e2d3c4b5a69788796a5b4c3d2e1f00f1e2d3c4b5a69788796a5b4c3d2e1f0\",\n      \"author\": \"agent\",\n      \"corrected\": true,\n      \"entry\": { \"kind\": \"screen\", \"node\": \"Shop.Ui\" },\n      \"path\": [\n        { \"stage\": \"ui\", \"node\": \"Shop.Ui\" },\n        { \"stage\": \"api\", \"node\": \"Shop.Api/GET /customers\" },\n        { \"stage\": \"handler\", \"node\": \"Shop.Api/CustomersController\" }\n      ],\n      \"changes\": [\n        { \"node\": \"Shop.Api/CustomersController\", \"what\": \"accept the discount code filter\" }\n      ],\n      \"principle\": { \"prop\": \"d.api\", \"element\": \"Shop.Api\" },\n      \"effects\": { \"callers\": 2, \"readers\": 1, \"consumers\": 0, \"unknown\": 0 }\n    }\n  ]\n}\n";
        await File.WriteAllTextAsync(Path.Combine(dir, "landing.json"), landing);
        var manifest = Path.Combine(dir, "handover.yaml");
        var text = await File.ReadAllTextAsync(manifest);
        text = text.Replace("evals: {}\n", "landing: \"landing.json\"\nevals: {}\n")
            + $"  - {{ path: \"landing.json\", hash: {DesigncHandoverReader.Hash16(landing)} }}\n";
        await File.WriteAllTextAsync(manifest, text);

        Assert.Equal("20261007-c4d072ba", (await Load(dir)).Id);

        await File.WriteAllTextAsync(Path.Combine(dir, "landing.json"), landing.Replace("\"corrected\": true", "\"corrected\": false"));
        await Assert.ThrowsAnyAsync<Exception>(() => Load(dir));
    }

    /// Split repos: elements.json may carry `repo` per element and handover.yaml lists `contracts_api` (OpenAPI files, hash-pinned).
    /// Both are optional, and the key is not `contracts` (compiled agent policies).
    private static async Task<string> TwoRepoCopy(bool withContract)
    {
        var dir = FixtureCopy();
        var elementsPath = Path.Combine(dir, "elements.json");
        var json = await File.ReadAllTextAsync(elementsPath);
        json = json.Replace("\"src/Fares.Portal/**\"\n      ],", "\"src/Fares.Portal/**\"\n      ],\n      \"repo\": \"Ui\",")
                   .Replace("\"id\": \"Fares Platform/Bookings DB\",", "\"id\": \"Fares Platform/Bookings DB\",\n      \"repo\": \"Api\",");
        await File.WriteAllTextAsync(elementsPath, json);
        var manifestPath = Path.Combine(dir, "handover.yaml");
        var manifest = await File.ReadAllTextAsync(manifestPath);
        manifest = System.Text.RegularExpressions.Regex.Replace(manifest, "path: \"elements.json\", hash: [0-9a-f]+", $"path: \"elements.json\", hash: {DesigncHandoverReader.Hash16(json)}");
        if (withContract)
        {
            const string api = "openapi: 3.0.3\ninfo: { title: Fares, version: 1.0.0 }\npaths: {}\n";
            Directory.CreateDirectory(Path.Combine(dir, "contracts", "openapi"));
            await File.WriteAllTextAsync(Path.Combine(dir, "contracts", "openapi", "fares.yaml"), api);
            manifest = manifest.Replace("evals: {}\n", "evals: {}\ncontracts_api: [\"contracts/openapi/fares.yaml\"]\n")
                + $"  - {{ path: \"contracts/openapi/fares.yaml\", hash: {DesigncHandoverReader.Hash16(api)} }}\n";
        }
        await File.WriteAllTextAsync(manifestPath, manifest);
        return dir;
    }

    [Fact]
    public async Task Elements_carry_their_repo_and_a_pinned_api_contract_is_read()
    {
        var h = await Load(await TwoRepoCopy(withContract: true));
        Assert.Equal("Ui", h.Elements.Single(e => e.Name == "Fares Portal").Repo.Value);
        Assert.Equal("Api", h.Elements.Single(e => e.Name == "Bookings DB").Repo.Value);
        Assert.True(h.Elements.Where(e => e.Name is not ("Fares Portal" or "Bookings DB")).All(e => e.Repo is null));
        Assert.Equal(["contracts/openapi/fares.yaml"], h.ApiContracts);
        Assert.Empty(h.Contracts); // the agent-policy key is untouched
    }

    [Fact]
    public async Task Without_contracts_api_the_handover_pins_no_api_contract()
    {
        var h = await Load(await TwoRepoCopy(withContract: false));
        Assert.Empty(h.ApiContracts);
    }

    [Fact]
    public async Task A_changed_api_contract_is_rejected_like_any_frozen_file()
    {
        var dir = await TwoRepoCopy(withContract: true);
        await File.AppendAllTextAsync(Path.Combine(dir, "contracts", "openapi", "fares.yaml"), "# edited\n");
        await Assert.ThrowsAnyAsync<Exception>(() => Load(dir));
    }

    [Fact]
    public async Task Fixture_maps_to_the_expected_handover()
    {
        var h = await Load(FixtureCopy());

        Assert.Equal("20261007-c4d072ba", h.Id);
        Assert.StartsWith("sha256:", h.Digest);

        var bookings = Assert.Single(h.Elements, e => e.Name == "Bookings DB");
        Assert.Equal("Fares Platform/Bookings DB", bookings.Id.Value);
        Assert.Equal(RiskLevel.High, bookings.Risk);
        Assert.Equal(["src/Fares.Data/**", "db/migrations/**", "tests/Fares.Data.Tests/**"], bookings.CodeAreas.Select(p => p.Value));
        Assert.Equal(
            ["Bookings DB", "Escalation Worker", "Fares API", "Fares Portal", "Surcharge Engine", "Weather Feed Adapter"],
            h.Elements.Select(e => e.Name).Order());
        Assert.Equal(RiskLevel.Low, h.Elements.Single(e => e.Name == "Fares Portal").Risk);

        var d = Assert.Single(h.Decisions);
        Assert.Equal("D-0001", d.Id.Value);
        Assert.StartsWith("Booking writes use optimistic concurrency", d.Statement);
        Assert.Equal(["Fares Platform/Bookings DB"], d.Binds.Select(b => b.Value));
        var check = Assert.Single(d.Checks);
        Assert.Equal(("p", "p check -tc tcOptimistic"), (check.Kind, check.Run));

        Assert.Equal(["registry/**", ".github/**", "scripts/verify/**"], h.ProtectedPaths.Select(p => p.Value).Take(3));
        Assert.Contains(".github/workflows/**", h.ProtectedPaths.Select(p => p.Value)); // built in, not listed by the handover
        Assert.Contains("Jenkinsfile", h.ProtectedPaths.Select(p => p.Value));
        Assert.Equal(["eCommitted"], h.EventVocabulary);

        // Only relationships between elements that own code are kept (the person and the external vendor do not).
        var rels = h.Relationships.Select(r => (r.From.Value, r.To.Value)).ToList();
        Assert.Contains(("Fares Platform/Fares API", "Fares Platform/Surcharge Engine"), rels);
        Assert.Contains(("Fares Platform/Escalation Worker", "Fares Platform/Bookings DB"), rels);
        Assert.DoesNotContain(rels, r => r.Item1 == "Traveller" || r.Item2 == "Weather Feed Vendor");
    }

    [Fact]
    public async Task Digest_is_stable_for_the_same_package()
    {
        Assert.Equal((await Load(FixtureCopy())).Digest, (await Load(FixtureCopy())).Digest);
    }

    [Fact]
    public async Task Unknown_bound_element_is_rejected()
    {
        var dir = FixtureCopy();
        var path = Path.Combine(dir, "decisions", "D-0001.yaml");
        await File.WriteAllTextAsync(path, (await File.ReadAllTextAsync(path)).Replace("binds: [Bookings DB]", "binds: [Bookings Store]"));
        RewriteHash(dir, "decisions/D-0001.yaml");

        var ex = await Assert.ThrowsAsync<FactoryRejectedException>(() => Load(dir));
        Assert.Contains("D-0001 binds 'Bookings Store', which is not an element in the model", ex.Errors);
    }

    [Fact]
    public async Task A_file_changed_after_freezing_is_rejected()
    {
        var dir = FixtureCopy();
        await File.AppendAllTextAsync(Path.Combine(dir, "model", "workspace.dsl"), "\n// edited after freeze\n");

        var ex = await Assert.ThrowsAsync<FactoryRejectedException>(() => Load(dir));
        Assert.Contains(ex.Errors, e => e.StartsWith("model/workspace.dsl does not match its frozen hash"));
    }

    [Fact]
    public async Task A_handover_without_elements_is_rejected()
    {
        var dir = FixtureCopy();
        var manifest = Path.Combine(dir, "handover.yaml");
        File.WriteAllLines(manifest, File.ReadAllLines(manifest).Where(l => !l.StartsWith("elements:")));

        var ex = await Assert.ThrowsAsync<FactoryRejectedException>(() => Load(dir));
        Assert.Contains("handover.yaml names no elements file; re-freeze it with a designc that writes elements.json", ex.Errors);
    }

    [Theory]
    [InlineData("p check -tc tcOptimistic", "p")]
    [InlineData("designc check --only DC002", "lint")]
    [InlineData("./scripts/verify/two-writers.sh assert", "script")]
    public void Check_kind_comes_from_the_command_prefix(string run, string kind) =>
        Assert.Equal(kind, DesigncHandoverReader.CheckKind(run));

    private static void RewriteHash(string dir, string rel)
    {
        var manifest = Path.Combine(dir, "handover.yaml");
        var text = File.ReadAllText(Path.Combine(dir, rel));
        var lines = File.ReadAllLines(manifest).Select(l => l.Contains($"path: \"{rel}\"")
            ? $"  - {{ path: \"{rel}\", hash: {DesigncHandoverReader.Hash16(text)} }}" : l);
        File.WriteAllLines(manifest, lines);
    }

    [Fact]
    public async Task A_handover_yaml_that_is_not_yaml_is_rejected_not_crashed()
    {
        var dir = FixtureCopy();
        await File.WriteAllTextAsync(Path.Combine(dir, "handover.yaml"), "id: [unclosed\n");

        var e = await Assert.ThrowsAsync<FactoryRejectedException>(() => Load(dir));

        Assert.Contains(e.Errors, x => x.Contains("handover.yaml is not readable"));
    }

    /// Rewrites D-0001's checks and re-hashes it in the manifest, as a freeze would.
    private static async Task<string> WithChecks(string checksYaml)
    {
        var dir = FixtureCopy();
        var file = Path.Combine(dir, "decisions", "D-0001.yaml");
        var text = (await File.ReadAllTextAsync(file)).Replace("checks:\n  - p check -tc tcOptimistic\n", checksYaml);
        await File.WriteAllTextAsync(file, text);
        var manifest = Path.Combine(dir, "handover.yaml");
        await File.WriteAllTextAsync(manifest, (await File.ReadAllTextAsync(manifest)).Replace("523ac918c3575abc", DesigncHandoverReader.Hash16(text)));
        return dir;
    }

    /// designc records/1: a check is the command string, or {id, run} with id optional; a missing id is chk- + the first 8 hex of hash16(trimmed run).
    [Fact]
    public async Task A_check_is_a_command_or_an_id_and_run_and_every_check_gets_designcs_id()
    {
        var dir = await WithChecks("checks:\n  - p check -tc tcOptimistic\n  - { id: bookings.lock, run: \"p check -tc tcDedupe\" }\n  - { run: \"  dotnet test  \" }\n");

        var checks = Assert.Single((await Load(dir)).Decisions).Checks.ToList();

        Assert.Equal(["p check -tc tcOptimistic", "p check -tc tcDedupe", "dotnet test"], checks.Select(c => c.Run));
        Assert.Equal(["p", "p", "script"], checks.Select(c => c.Kind));
        Assert.Equal(
            ["chk-" + DesigncHandoverReader.Hash16("p check -tc tcOptimistic")[..8], "bookings.lock", "chk-" + DesigncHandoverReader.Hash16("dotnet test")[..8]],
            checks.Select(c => c.CheckId));
    }

    [Theory]
    [InlineData("checks:\n  - { id: x }\n")]                          // no run
    [InlineData("checks:\n  - { run: \"p check\", kind: p }\n")]        // a key records/1 does not allow
    [InlineData("checks:\n  - { id: \"has space\", run: \"p check\" }\n")] // id outside [A-Za-z0-9._-]
    public async Task A_check_object_that_is_not_id_and_run_rejects_the_handover(string checksYaml)
    {
        var dir = await WithChecks(checksYaml);

        var e = await Assert.ThrowsAsync<FactoryRejectedException>(() => Load(dir));
        Assert.Contains(e.Errors, m => m.Contains("D-0001") && m.Contains("check"));
    }

    // ---- elements/3 ----

    private static async Task<FactoryRejectedException> Refused(Func<string, string> mutate, string contractsApi = "[\"contracts/openapi/shop.yaml\"]") =>
        await Assert.ThrowsAsync<FactoryRejectedException>(() => DesigncHandoverElementsContractTests.LoadElements3(mutate, contractsApi));

    [Fact]
    public async Task Elements_3_without_in_scope_or_reserved_reads_as_a_design_handover()
    {
        var h = await DesigncHandoverElementsContractTests.LoadElements3(t =>
        {
            var node = System.Text.Json.Nodes.JsonNode.Parse(t)!.AsObject();
            node.Remove("reserved");
            foreach (var e in node["elements"]!.AsArray()) e!.AsObject().Remove("in_scope");
            return node.ToJsonString();
        });
        Assert.All(h.Elements, e => Assert.True(e.InScope));
    }

    [Fact]
    public async Task Elements_3_refuses_an_unknown_role() =>
        Assert.Contains((await Refused(t => t.Replace("\"role\": \"serves\"", "\"role\": \"owns\""))).Errors, m => m.Contains("role 'owns'"));

    [Fact]
    public async Task Elements_3_refuses_calls_on_an_event() =>
        Assert.Contains((await Refused(t => t.Replace("\"role\": \"publishes\"", "\"role\": \"calls\""))).Errors, m => m.Contains("needs kind 'operation'"));

    [Fact]
    public async Task Elements_3_refuses_an_operation_file_that_is_not_in_contracts_api() =>
        Assert.Contains((await Refused(t => t, "[]")).Errors, m => m.Contains("is not one of contracts_api"));

    [Fact]
    public async Task Elements_3_refuses_two_ends_that_disagree_on_version()
    {
        var e = await Refused(t =>
        {
            var at = t.LastIndexOf("e4d923886810a964", StringComparison.Ordinal);
            return t[..at] + "0000000000000000" + t[(at + 16)..];
        });
        Assert.Contains(e.Errors, m => m.Contains("listOrders on Shop/Web → Shop/Api: the two ends disagree on version"));
    }

    [Fact]
    public async Task Interfaces_in_an_elements_2_document_are_refused() =>
        Assert.Contains((await Refused(t => t.Replace("elements/3", "elements/2"))).Errors, m => m.Contains("only allowed in designc.handover.elements/3"));

    [Fact]
    public async Task Elements_4_is_refused_naming_the_accepted_schemas() =>
        Assert.Contains((await Refused(t => t.Replace("elements/3", "elements/4"))).Errors,
            m => m.Contains("elements/1") && m.Contains("elements/2") && m.Contains("elements/3"));
}
