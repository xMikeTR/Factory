using System.Text.Json;
using System.Text.Json.Nodes;
using Factory.Core;
using Factory.Harness;
using Factory.Harness.Policy;
using Factory.Integration.Tests.Support;
using Factory.S2;
using Microsoft.FSharp.Collections;
using Xunit;

namespace Factory.Integration.Tests.Generation;

/// Slice 4a: the event contracts of a handover become files in the codegen phase, seeded and drift-checked like the other contracts.
public sealed class EventCodegenTests
{
    private const string Element = "Fares Platform/Bookings DB";
    private const string Csharp = "generated/contracts/events/csharp/Orders/OrderPlaced.g.cs";
    private const string RoundTrip = "generated/contracts/event-tests/Orders/OrderPlaced.RoundTrip.g.cs";
    private const string Ts = "generated/contracts/events/ts/orders/order-placed.ts";

    private static string Events(string element, string fieldType = "decimal") => $$"""
        [{ "pack": "orders", "name": "OrderPlaced", "version": "v1", "publishers": ["{{element}}"], "consumers": ["{{element}}"],
           "fields": [ { "name": "orderId", "type": "id" }, { "name": "total", "object": "Money" }, { "name": "status", "oneOf": ["new", "paid"] } ],
           "definitions": [ { "name": "Money", "fields": [ { "name": "amount", "type": "{{fieldType}}" }, { "name": "rate_on_line", "type": "percent" } ] } ] }]
        """;

    private static Task<TeamHarness> HarnessAsync(string? fieldType = null, Func<FactorySettings, FactorySettings>? settings = null) =>
        TeamHarness.CreateAsync(new ScriptedChatClient(), new Limits(8, 3), codegen: new FakeCodeGenerator(),
            shapeHandover: b => b.WithEvents(Events(Element, fieldType ?? "decimal")), shapeSettings: settings);

    private static string Out(TeamHarness h, string rel) =>
        Path.Combine(CodegenPhase.WorkDir(h.Services.Settings.Workspace.RunDir(TeamHarness.RunId)), "out", ".", rel);

    [Fact]
    public async Task Events_alone_generate_the_record_and_its_round_trip_test_without_running_the_external_generator()
    {
        var gen = new FakeCodeGenerator();
        using var h = await TeamHarness.CreateAsync(new ScriptedChatClient(), new Limits(8, 3), codegen: gen,
            shapeHandover: b => b.WithEvents(Events(Element)));
        Assert.Null(await CodegenPhase.GenerateAsync(h.Services, TeamHarness.RunId, h.Handover, default));
        Assert.Equal(0, gen.Calls);
        var record = await File.ReadAllTextAsync(Out(h, Csharp));
        Assert.Contains("JsonPropertyName(\"rate_on_line\")", record);
        Assert.Contains("public const string EventName = \"OrderPlaced\";", record);
        Assert.True(File.Exists(Out(h, RoundTrip)));
        Assert.False(File.Exists(Out(h, Ts)), "no TS contracts in this repo, so no TS event type");
        var row = Assert.Single(h.Rows(LedgerKinds.Codegen));
        Assert.Equal("generated", row.Outcome);
        using var doc = JsonDocument.Parse(row.Payload!);
        Assert.Equal("OrderPlaced", Assert.Single(doc.RootElement.GetProperty("events").EnumerateArray()).GetProperty("name").GetString());
    }

    [Fact]
    public async Task Two_runs_give_byte_identical_files_and_manifest()
    {
        async Task<(string Manifest, string Record, string Test)> RunAsync()
        {
            using var h = await HarnessAsync();
            await CodegenPhase.GenerateAsync(h.Services, TeamHarness.RunId, h.Handover, default);
            var manifest = await File.ReadAllTextAsync(Path.Combine(CodegenPhase.WorkDir(h.Services.Settings.Workspace.RunDir(TeamHarness.RunId)), CodegenPhase.ManifestFile));
            return (manifest, await File.ReadAllTextAsync(Out(h, Csharp)), await File.ReadAllTextAsync(Out(h, RoundTrip)));
        }
        Assert.Equal(await RunAsync(), await RunAsync());
    }

    [Fact]
    public async Task A_type_with_no_generated_form_ends_the_run_and_names_the_field()
    {
        using var h = await HarnessAsync(fieldType: "blob");
        var finished = await CodegenPhase.GenerateAsync(h.Services, TeamHarness.RunId, h.Handover, default);
        Assert.Equal("codegen_failed", finished?.Status);
        Assert.Contains("amount", finished!.Detail);
        Assert.Contains("blob", finished.Detail);
    }

    [Fact]
    public async Task The_policy_override_changes_the_generated_type()
    {
        var types = MapModule.OfSeq(new[] { Tuple.Create("id", "Guid"), Tuple.Create("money", "string") });
        using var h = await HarnessAsync(settings: s => s with { Codegen = s.Codegen with { CodegenEventTypes = types } });
        await CodegenPhase.GenerateAsync(h.Services, TeamHarness.RunId, h.Handover, default);
        Assert.Contains("Guid OrderId", await File.ReadAllTextAsync(Out(h, Csharp)));
    }

    [Fact]
    public async Task Seeding_puts_the_files_in_the_generated_area_and_drift_is_reported()
    {
        using var h = await HarnessAsync();
        await CodegenPhase.GenerateAsync(h.Services, TeamHarness.RunId, h.Handover, default);
        await CodegenPhase.SeedAsync(h.Services, TeamHarness.RunId, default);
        var integration = h.Services.Git.IntegrationPath(TeamHarness.RunId);
        Assert.True(File.Exists(Path.Combine(integration, Csharp)));
        Assert.True(File.Exists(Path.Combine(integration, RoundTrip)));
        Assert.Empty(CodegenPhase.Drift(h.Services, TeamHarness.RunId));
        File.AppendAllText(Path.Combine(integration, Csharp), "// edit\n");
        Assert.Equal([$"modified: {Csharp}"], Assert.Single(CodegenPhase.Drift(h.Services, TeamHarness.RunId)).Drift.ToArray());
    }

    [Fact]
    public async Task The_manifest_lists_the_events_for_the_boundary_check_and_a_hand_written_type_of_that_name_is_a_finding()
    {
        using var h = await HarnessAsync();
        await CodegenPhase.GenerateAsync(h.Services, TeamHarness.RunId, h.Handover, default);
        var events = CodegenPhase.BoundaryEvents(h.Services.Settings.Workspace.RunDir(TeamHarness.RunId), ".");
        Assert.Equal([("orders", "OrderPlaced", "cs")], events.ToArray());
        var added = ListModule.OfSeq(new[] { Tuple.Create("src/Own.cs", ListModule.OfSeq(new[] { Tuple.Create(3, "public record OrderPlaced(string Id);") })) });
        var found = GeneratedBoundary.allFindings(FSharpList<GeneratedBoundary.Op>.Empty, FSharpList<Tuple<string, string>>.Empty,
            ListModule.OfSeq(events.Select(e => Tuple.Create(e.Pack, e.Name, e.Lang))), added);
        var f = Assert.Single(found);
        Assert.Equal("event", f.Kind);
        Assert.Contains(Csharp, f.Hint);
    }

    [Fact]
    public async Task The_generated_files_are_named_in_the_task_and_planner_briefs_and_a_handover_without_events_is_unchanged()
    {
        using var h = await HarnessAsync();
        await CodegenPhase.GenerateAsync(h.Services, TeamHarness.RunId, h.Handover, default);
        var files = CodegenPhase.GeneratedFiles(h.Services.Settings.Workspace.RunDir(TeamHarness.RunId));
        var task = Plans.Task("T-001", Plans.Auto("x", "true"));
        var brief = Factory.S2.Teams.Briefs.Task(h.Handover, task, [], null, null, null, generated: files).Text;
        Assert.Contains("## Event contracts generated for this design", brief);
        Assert.Contains(Csharp, brief);
        Assert.Contains(Csharp, Factory.S2.Teams.Briefs.EventsSection(h.Handover, files));
        using var plain = await TeamHarness.CreateAsync(new ScriptedChatClient(), new Limits(8, 3));
        Assert.DoesNotContain("Event contracts", Factory.S2.Teams.Briefs.Task(plain.Handover, task, [], null, null, null, generated: []).Text);
        Assert.Null(Factory.S2.Teams.Briefs.EventsSection(plain.Handover, []));
    }

    [Fact]
    public async Task The_handover_check_reports_an_event_that_cannot_be_generated_naming_the_field()
    {
        using var h = await HarnessAsync(fieldType: "blob");
        var issue = Assert.Single(HandoverChecks.Events(h.Handover, null));
        Assert.Equal(HandoverChecks.EventContractError, issue.Code);
        Assert.Contains("amount", issue.Message);
        using var ok = await HarnessAsync();
        Assert.Empty(HandoverChecks.Events(ok.Handover, null));
    }

    [Fact]
    public void The_policy_reads_codegen_events_types_and_refuses_a_clr_type_outside_the_list()
    {
        var dir = Directory.CreateTempSubdirectory("policy").FullName;
        Directory.CreateDirectory(Path.Combine(dir, ".factory"));
        void Write(string t) => File.WriteAllText(Path.Combine(dir, ".factory", "policy.yaml"), $"codegen:\n  events:\n    types:\n{t}");
        Write("      id: Guid\n      money: string\n");
        var map = CodegenPolicyFile.Load(dir).EventTypes!;
        Assert.Equal("Guid", map["id"]);
        Assert.Equal("string", map["money"]);
        Write("      id: Uri\n");
        Assert.Contains("Uri", Assert.Throws<FactoryRejectedException>(() => CodegenPolicyFile.Load(dir)).Message + string.Join(" ", Assert.Throws<FactoryRejectedException>(() => CodegenPolicyFile.Load(dir)).Errors));
        Write("      bool: string\n");
        Assert.Throws<FactoryRejectedException>(() => CodegenPolicyFile.Load(dir));
        File.Delete(Path.Combine(dir, ".factory", "policy.yaml"));
        Assert.Null(CodegenPolicyFile.Load(dir).EventTypes);
    }
}
