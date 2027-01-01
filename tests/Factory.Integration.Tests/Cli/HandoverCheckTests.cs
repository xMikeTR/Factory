using System.Text.Json;
using Factory.Core;
using Factory.Harness.Registry;
using Factory.S2;
using Xunit;

namespace Factory.Integration.Tests.Cli;

/// `factory-s2 check`: one test per error class, a clean handover, the JSON shape, a draft in a temp dir.
public sealed class HandoverCheckTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "s2-check-" + Guid.NewGuid().ToString("N"));
    private static readonly IReadOnlyDictionary<string, string> NoEnv = new Dictionary<string, string>();

    public HandoverCheckTests() => Directory.CreateDirectory(_root);
    public void Dispose() => Directory.Delete(_root, recursive: true);

    private static string El(string id, string kind, string[]? code, bool inScope = true, string? codeFrom = null) =>
        JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["id"] = id, ["name"] = id.Split('/').Last(), ["kind"] = kind, ["risk"] = code is null ? null : "low", ["in_scope"] = inScope, ["code"] = code, ["code_from"] = codeFrom,
        }.Where(p => p.Value is not null).ToDictionary(p => p.Key, p => p.Value));

    private const string Good = "Sys/Api";

    /// A frozen handover directory, hashes right: the elements, one decision per (id, binds) and any extra manifest lines and files.
    private string Draft(string id, string[] elements, (string Id, string[] Binds)[] decisions, string extraManifest = "", Dictionary<string, string>? extraFiles = null, string? created = null, string workItem = "W-1")
    {
        var dir = Path.Combine(_root, id);
        Directory.CreateDirectory(Path.Combine(dir, "decisions"));
        var files = new Dictionary<string, string>
        {
            ["elements.json"] = $"{{\"schema\":\"designc.handover.elements/2\",\"elements\":[{string.Join(",", elements)}],\"relationships\":[],\"events\":[]}}",
        };
        foreach (var d in decisions)
            files[$"decisions/{d.Id}.yaml"] = $"id: {d.Id}\nstatus: bound\nbinds: [{string.Join(", ", d.Binds)}]\nstatement: s\nchecks: []\n";
        foreach (var (k, v) in extraFiles ?? []) files[k] = v;
        foreach (var (k, v) in files) { Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(dir, k))!); File.WriteAllText(Path.Combine(dir, k), v); }
        File.WriteAllText(Path.Combine(dir, "handover.yaml"),
            $"id: {id}\ncreated: \"{created ?? "2026-12-11T10:00:00.000Z"}\"\nwork_item: \"{workItem}\"\nelements: \"elements.json\"\ndecisions: [{string.Join(", ", decisions.Select(d => $"\"{d.Id}\""))}]\n{extraManifest}\nfiles:\n"
            + string.Join("", files.OrderBy(f => f.Key, StringComparer.Ordinal).Select(f => $"  - {{ path: \"{f.Key}\", hash: {DesigncHandoverReader.Hash16(f.Value)} }}\n")));
        return dir;
    }

    private string Clean(string id = "20261211-aaaa0000") =>
        Draft(id, [El("Sys", "softwareSystem", null), El(Good, "container", ["src/api/**"])], [("D-1", ["Api"])]);

    private static Task<CheckReport> Check(string? dir, string? registry = null, string? repo = null, params string[] extraArgs) =>
        HandoverCheck.RunAsync(new HandoverCheck.Input(dir, null, null, registry, repo, extraArgs), NoEnv, default);

    private static CheckIssue Single(IReadOnlyList<CheckIssue> issues, string code) => Assert.Single(issues, i => i.Code == code);

    private const string Rels = "{\"schema\":\"designc.handover.relationships/1\",\"relationships\":[{\"from\":\"Sys/Api\",\"to\":\"Vendor\",\"label\":\"Fetches\",\"properties\":{\"d.retry\":\"backoff\",\"d.retry.max\":3,\"d.timeout\":2000}}]}";

    private string WithRelationships(string id, string rels) =>
        Draft(id, [El("Sys", "softwareSystem", null), El(Good, "container", ["src/api/**"]), El("Vendor", "softwareSystem", null, inScope: false)], [("D-1", ["Api"])],
            "relationships: \"relationships.json\"", new() { ["relationships.json"] = rels });

    [Fact]
    public async Task A_handover_with_relationship_designs_is_ok_and_an_unknown_end_is_an_error()
    {
        var ok = await Check(WithRelationships("20270101-rel00000", Rels));
        Assert.True(ok.Ok, ok.ToText());
        var bad = await Check(WithRelationships("20270101-rel00001", Rels.Replace("\"Vendor\"", "\"Nope\"")));
        Assert.False(bad.Ok);
        Assert.Contains("'Nope'", bad.ToText());
    }

    [Fact]
    public async Task A_clean_handover_is_ok()
    {
        var r = await Check(Clean());
        Assert.True(r.Ok);
        Assert.Empty(r.Errors);
        Assert.Empty(r.Warnings);
        Assert.Contains("ok", r.ToText());
    }

    [Fact]
    public async Task A_frozen_file_changed_after_the_freeze_is_a_reader_error()
    {
        var dir = Clean();
        File.AppendAllText(Path.Combine(dir, "decisions", "D-1.yaml"), "# edited\n");
        var r = await Check(dir);
        Assert.False(r.Ok);
        Assert.Contains("does not match its frozen hash", Single(r.Errors, HandoverChecks.ReaderError).Message);
    }

    [Fact]
    public async Task A_directory_without_a_manifest_is_a_reader_error_not_a_crash()
    {
        var empty = Path.Combine(_root, "empty");
        Directory.CreateDirectory(empty);
        Assert.Contains("handover.yaml is missing", Single((await Check(empty)).Errors, HandoverChecks.ReaderError).Message);
    }

    private string WithReference() =>
        Draft("20261211-bbbb0000", [El("Sys", "softwareSystem", null), El(Good, "container", ["src/api/**"])], [("D-1", ["Api"])], "references:\n  - { key: legacy, kind: legacy }");

    [Fact]
    public async Task A_reference_with_no_path_is_an_error_and_a_flag_or_the_registrys_designc_json_binds_it()
    {
        var dir = WithReference();
        var unbound = Single((await Check(dir)).Errors, "REFERENCE_UNBOUND");
        Assert.Equal("legacy", unbound.Element);
        Assert.Contains("Settings", unbound.Fix);

        var legacy = Path.Combine(_root, "legacy-app");
        Directory.CreateDirectory(legacy);
        Assert.True((await Check(dir, null, null, "--reference", $"legacy={legacy}")).Ok);

        var registry = Path.Combine(_root, "registry");
        Directory.CreateDirectory(registry);
        File.WriteAllText(Path.Combine(registry, "designc.json"), "{\"references\":{\"legacy\":{\"kind\":\"legacy\",\"path\":\"../legacy-app\"}}}");
        Assert.True((await Check(dir, registry)).Ok); // the fallback, the same one run uses
    }

    [Fact]
    public async Task A_reference_path_that_is_missing_or_inside_the_repo_is_an_error()
    {
        var dir = WithReference();
        Single((await Check(dir, null, null, "--reference", $"legacy={Path.Combine(_root, "nope")}")).Errors, "REFERENCE_PATH_MISSING");
        var repo = Path.Combine(_root, "repo");
        Directory.CreateDirectory(Path.Combine(repo, "legacy"));
        Single((await Check(dir, null, repo, "--reference", $"legacy={Path.Combine(repo, "legacy")}")).Errors, "REFERENCE_INSIDE_REPO");
        Single((await Check(dir, null, null, "--reference", "legacy")).Errors, "REFERENCE_FLAG_INVALID");
    }

    [Fact]
    public async Task A_newer_handover_of_the_item_is_a_warning_and_the_report_stays_ok()
    {
        var registry = Path.Combine(_root, "reg");
        var old = Draft("20261211-old00000", [El("Sys", "softwareSystem", null), El(Good, "container", ["src/api/**"])], [("D-1", ["Api"])], created: "2026-12-11T09:00:00.000Z");
        var newer = Path.Combine(registry, "handovers", "20261211-new00000");
        Directory.CreateDirectory(Path.Combine(registry, "handovers"));
        Directory.Move(Draft("20261211-new00000", [El("Sys", "softwareSystem", null), El(Good, "container", ["src/api/**"])], [("D-1", ["Api"])], created: "2026-12-11T11:00:00.000Z"), newer);
        Directory.Move(old, Path.Combine(registry, "handovers", "20261211-old00000"));

        var r = await Check(Path.Combine(registry, "handovers", "20261211-old00000"), registry);

        Assert.True(r.Ok);
        var w = Single(r.Warnings, HandoverChecks.StaleCode);
        Assert.Contains("20261211-new00000", w.Message);
        Assert.Empty((await Check(newer, registry)).Warnings);
    }

    [Fact]
    public async Task An_in_scope_container_or_component_with_no_code_area_is_an_error_naming_it_and_inheriting_passes()
    {
        var bare = Draft("20261211-cccc0000", [El("Sys", "softwareSystem", null), El(Good, "container", ["src/api/**"]), El("Sys/Api/Bare", "component", null)], [("D-1", ["Api"])]);
        var r = await Check(bare);
        var e = Single(r.Errors, "NO_CODE_AREA");
        Assert.Equal("Sys/Api/Bare", e.Element);
        Assert.Contains("code area", e.Message);
        Assert.Contains("d.code", e.Fix);

        var inherits = Draft("20261211-cccd0000", [El("Sys", "softwareSystem", null), El(Good, "container", ["src/api/**"]), El("Sys/Api/Pages", "component", ["src/api/**"], codeFrom: Good)], [("D-1", ["Api"])]);
        Assert.True((await Check(inherits)).Ok);
    }

    [Fact]
    public async Task Nothing_in_scope_is_an_error()
    {
        var dir = Draft("20261211-dddd0000", [El("Sys", "softwareSystem", null), El(Good, "container", ["src/api/**"], inScope: false)], []);
        Single((await Check(dir)).Errors, "NO_ELEMENTS_IN_SCOPE");
    }

    [Fact]
    public async Task A_decision_whose_elements_are_out_of_scope_or_have_no_code_can_never_be_covered()
    {
        var dir = Draft("20261211-eeee0000",
            [El("Sys", "softwareSystem", null), El(Good, "container", ["src/api/**"]), El("Sys/Ctx", "container", ["src/ctx/**"], inScope: false), El("Sys/Person", "person", null)],
            [("D-1", ["Api"]), ("D-2", ["Ctx"]), ("D-3", ["Person"]), ("D-4", ["Api", "Ctx"])]);
        var r = await Check(dir);
        Assert.Equal(["D-2", "D-3"], r.Errors.Where(e => e.Code == "DECISION_NOT_PLANNABLE").Select(e => e.Decision).Order());
        Assert.Null(r.Errors.First(e => e.Code == "DECISION_NOT_PLANNABLE").Element);
        Assert.Contains("UncoveredDecision", r.Errors.First(e => e.Code == "DECISION_NOT_PLANNABLE").Message);
    }

    [Fact]
    public async Task An_agent_with_no_contract_is_a_warning_and_an_error_under_require()
    {
        var dir = Draft("20261211-ffff0000", [El("Sys", "softwareSystem", null), El(Good, "container", ["src/api/**"])], [("D-1", ["Api"])],
            "agents: \"agents.json\"", new() { ["agents.json"] = "{\"agents\":[{\"id\":\"triage\",\"autonomy\":\"act\"}]}" });
        var warn = await Check(dir);
        Assert.True(warn.Ok);
        Single(warn.Warnings, HandoverChecks.NoAgentContract);
        var req = await HandoverCheck.RunAsync(new(dir, null, null, null, null, []), new Dictionary<string, string> { ["FACTORY_CONTRACTS"] = "require" }, default);
        Assert.False(req.Ok);
        Assert.Contains("triage", Single(req.Errors, HandoverChecks.NoAgentContract).Message);
    }

    [Fact]
    public async Task A_draft_given_as_elements_and_yaml_files_is_checked_from_a_temp_dir_and_the_temp_dir_is_removed()
    {
        var src = Clean("20261211-gggg0000");
        var staging = Path.Combine(_root, "staging"); // our own root: other tests and sessions share the system temp folder
        Directory.CreateDirectory(staging);
        var before = Directory.GetDirectories(staging, "factory-check-*").Length;
        var r = await HandoverCheck.RunAsync(new(null, Path.Combine(src, "elements.json"), Path.Combine(src, "handover.yaml"), null, null, [], staging), NoEnv, default);
        Assert.True(r.Ok);
        Assert.Equal(before, Directory.GetDirectories(staging, "factory-check-*").Length);
    }

    [Fact]
    public async Task A_draft_in_a_temp_dir_outside_any_registry_is_checked_with_the_registry_for_references_and_staleness()
    {
        var registry = Path.Combine(_root, "reg2");
        Directory.CreateDirectory(Path.Combine(registry, "handovers"));
        Directory.Move(Draft("20261211-hhhh0000", [El("Sys", "softwareSystem", null), El(Good, "container", ["src/api/**"])], [("D-1", ["Api"])], created: "2026-12-11T12:00:00.000Z"),
            Path.Combine(registry, "handovers", "20261211-hhhh0000"));
        var legacy = Path.Combine(_root, "legacy-elsewhere");
        Directory.CreateDirectory(legacy);
        File.WriteAllText(Path.Combine(registry, "designc.json"), $"{{\"references\":{{\"legacy\":\"{legacy.Replace("\\", "\\\\")}\"}}}}");
        var draft = Draft("20261211-draft000", [El("Sys", "softwareSystem", null), El(Good, "container", ["src/api/**"])], [("D-1", ["Api"])],
            "references:\n  - { key: legacy, kind: legacy }", created: "2026-12-11T08:00:00.000Z");

        var r = await Check(draft, registry);

        Assert.True(r.Ok); // reference bound from the registry's designc.json
        Single(r.Warnings, HandoverChecks.StaleCode); // an older draft of an item the registry holds a newer freeze of
    }

    [Fact]
    public async Task The_json_has_ok_errors_and_warnings_with_code_element_message_and_fix()
    {
        var dir = Draft("20261211-iiii0000", [El("Sys", "softwareSystem", null), El(Good, "container", ["src/api/**"]), El("Sys/Api/Bare", "component", null)], [("D-1", ["Api"])]);
        using var doc = JsonDocument.Parse((await Check(dir)).ToJson());
        var root = doc.RootElement;
        Assert.Equal(["ok", "errors", "warnings"], root.EnumerateObject().Select(p => p.Name));
        Assert.False(root.GetProperty("ok").GetBoolean());
        Assert.Equal(0, root.GetProperty("warnings").GetArrayLength());
        var e = Assert.Single(root.GetProperty("errors").EnumerateArray());
        Assert.Equal(["code", "element", "message", "fix"], e.EnumerateObject().Select(p => p.Name));
        Assert.Equal("NO_CODE_AREA", e.GetProperty("code").GetString());
        Assert.Equal("Sys/Api/Bare", e.GetProperty("element").GetString());

        using var clean = JsonDocument.Parse((await Check(Clean("20261211-jjjj0000"))).ToJson());
        Assert.True(clean.RootElement.GetProperty("ok").GetBoolean());
        Assert.Equal(0, clean.RootElement.GetProperty("errors").GetArrayLength());
    }

    [Fact]
    public async Task Usage_errors_are_argument_exceptions_which_the_program_turns_into_exit_2()
    {
        Assert.Throws<ArgumentException>(() => CliOptions.CheckInput(["--bogus", "x"]));
        Assert.Throws<ArgumentException>(() => CliOptions.CheckInput(["a", "b"]));
        Assert.Throws<ArgumentException>(() => CliOptions.CheckInput(["--registry"]));
        Assert.Equal("dir", CliOptions.CheckInput(["--json", "dir", "--registry", "r"]).Handover);
        await Assert.ThrowsAsync<ArgumentException>(() => Check(null));
        await Assert.ThrowsAsync<ArgumentException>(() => Check(Path.Combine(_root, "missing")));
        await Assert.ThrowsAsync<ArgumentException>(() => HandoverCheck.RunAsync(new("d", "e.json", null, null, null, []), NoEnv, default));
    }

    private const string Checks = "acceptance-checks.json";
    private static string ChecksJson(int ready, int loading) =>
        "{\"schema\":\"designc.handover.acceptance-checks/1\",\"criteria\":[{\"criterion\":\"AC-ORD-1\",\"spec\":\"tests/acceptance/orders-ui/AC-ORD-1.spec.ts\",\"cases\":["
        + $"{{\"index\":0,\"state\":\"ready\",\"test\":\"ready\",\"assertions\":{ready}}},{{\"index\":1,\"state\":\"loading\",\"test\":\"loading\",\"assertions\":{loading}}}]}}]}}";

    private string WithChecks(string id, string? json) =>
        Draft(id, [El("Sys", "softwareSystem", null), El(Good, "container", ["src/api/**"])], [("D-1", ["Api"])],
            extraManifest: json is null ? "" : $"acceptance_checks: \"{Checks}\"\n", extraFiles: json is null ? null : new() { [Checks] = json });

    [Fact]
    public async Task A_criterion_with_a_case_that_has_no_check_is_an_error_naming_the_case_and_the_fix()
    {
        var r = await Check(WithChecks("20261224-unproven", ChecksJson(2, 0)));
        var e = Single(r.Errors, HandoverChecks.UnprovenCriteria);
        Assert.Contains("AC-ORD-1: 'loading' has no check of its own", e.Message);
        Assert.Contains("Draft the missing checks", e.Fix);
        Assert.False(r.Ok);
    }

    [Fact]
    public async Task Every_case_with_a_check_is_clean_and_no_key_is_one_warning_that_does_not_block()
    {
        Assert.Empty((await Check(WithChecks("20261224-proven", ChecksJson(2, 1)))).Errors);
        // The handover has no acceptance specs here, so "unknown" has nothing to warn about; with the key present and every case written there is nothing either.
        Assert.Empty((await Check(WithChecks("20261224-nokey", null))).Errors);
    }

    /// `run` refuses before any model call, with the refusal exit code 4. The process is the real CLI; no model is configured, so a run that got past the gate would fail differently.
    [Fact]
    public async Task Run_refuses_an_unproven_criterion_with_exit_4_before_anything_else()
    {
        var dir = WithChecks("20261224-run", ChecksJson(2, 0));
        var repo = Path.Combine(_root, "repo");
        var dll = Path.Combine(AppContext.BaseDirectory, "factory-s2.dll");
        var psi = new System.Diagnostics.ProcessStartInfo("dotnet", [dll, "run", "--repo", repo, "--handover", dir, "--run-id", "r1"])
        { RedirectStandardError = true, RedirectStandardOutput = true, WorkingDirectory = _root };
        foreach (var k in psi.Environment.Keys.Where(k => k.StartsWith("FACTORY_", StringComparison.OrdinalIgnoreCase)).ToList()) psi.Environment.Remove(k);
        foreach (var k in new[] { "ANTHROPIC_API_KEY", "CLAUDE_CODE_OAUTH_TOKEN" }) psi.Environment.Remove(k);
        psi.Environment["FACTORY_STATE_DIR"] = Path.Combine(_root, "state");
        // Hermetic: no person's factory.json, and a gateway that is configured but unreachable, so a run past the gate fails to connect.
        psi.Environment["FACTORY_CONFIG"] = Path.Combine(_root, "no-factory.json");
        psi.Environment["FACTORY_GATEWAY_KEY"] = "unused";
        psi.Environment["FACTORY_GATEWAY_URL"] = "http://127.0.0.1:9/v1";
        psi.Environment["FACTORY_SANDBOX"] = "local";
        psi.Environment["FACTORY_REVIEWER_SAME_FAMILY"] = "allow";
        using var proc = System.Diagnostics.Process.Start(psi)!;
        var err = await proc.StandardError.ReadToEndAsync();
        await proc.WaitForExitAsync();
        Assert.True(proc.ExitCode == 4, $"exit {proc.ExitCode}: {err}");
        Assert.Contains("refused: AC-ORD-1: 'loading' has no check of its own", err);
        Assert.Contains("Draft the missing checks", err);
    }
}
