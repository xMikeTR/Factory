using System.Text.Json;
using Factory.Core;
using Factory.Harness;
using Factory.Harness.Registry;
using Factory.Integration.Tests.Support;
using Factory.S2;
using Microsoft.FSharp.Collections;
using Microsoft.FSharp.Core;
using Xunit;

namespace Factory.Integration.Tests.Registry;

/// U4: a handover with UI elements and no screen for them says so (reader keys, check, run start, ledger row, registry row).
public sealed class UiSkippedTests
{
    private static readonly S2Config Config = new(["registry/**", ".github/**", "scripts/verify/**"]);
    private static readonly IReadOnlyDictionary<string, string> NoEnv = new Dictionary<string, string>();

    private static string Copy()
    {
        var dir = Path.Combine(Path.GetTempPath(), "s2-uiskipped-" + Guid.NewGuid().ToString("N"));
        CopyDir(Path.Combine(AppContext.BaseDirectory, "Fixtures", "handover"), dir);
        return dir;
    }

    private static void CopyDir(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (var f in Directory.GetFiles(from)) File.Copy(f, Path.Combine(to, Path.GetFileName(f)));
        foreach (var d in Directory.GetDirectories(from)) CopyDir(d, Path.Combine(to, Path.GetFileName(d)));
    }

    private static async Task<string> WithManifest(string extra)
    {
        var dir = Copy();
        var path = Path.Combine(dir, "handover.yaml");
        await File.WriteAllTextAsync(path, (await File.ReadAllTextAsync(path)).Replace("evals: {}\n", "evals: {}\n" + extra));
        return dir;
    }

    private static Task<Handover> Load(string dir) => new DesigncHandoverReader().LoadAsync(dir, Config, CancellationToken.None);

    private static Handover With(Handover b, string[] unchecked_, bool required) =>
        new(b.Id, b.Digest, b.Elements, b.Decisions, b.ProtectedPaths, b.EventVocabulary, b.Relationships, b.AcceptanceSpecs, b.WorkItem, b.DesignTokens, b.DesignVersion,
            b.AcceptanceCriteria, b.LoopSpecs, b.References, b.Contracts, b.Uncovered, b.ApiContracts, b.RequirementRisk, b.RequirementDataClass, b.Ui, b.Tests,
            b.ScenarioTests, b.ScenarioSkipped, b.Interfaces, b.ApiContractTexts, b.Dependencies, b.ApiScenarios, b.Entities, b.PropertyTests, b.Change, b.Units,
            ListModule.OfSeq(unchecked_), required, b.PObserve, null, b.Invariants, b.RelationshipDesigns, b.EventContracts);

    // ---- reader ----

    [Fact]
    public async Task Both_keys_are_read_and_survive_the_handover_json()
    {
        var h = await Load(await WithManifest("ui_unchecked: [\"Sys/Web\", \"Sys/Admin\"]\nui_required: true\n"));
        Assert.Equal(["Sys/Web", "Sys/Admin"], h.UiUnchecked);
        Assert.True(h.UiRequired);
        var back = Core.Core.ParseHandover(Core.Core.HandoverJson(h));
        Assert.Equal(h.UiUnchecked, back.UiUnchecked);
        Assert.True(back.UiRequired);
    }

    [Fact]
    public async Task Absent_keys_read_empty_and_leave_the_serialised_handover_unchanged()
    {
        var h = await Load(Copy());
        Assert.Empty(h.UiUnchecked);
        Assert.False(h.UiRequired);
        var json = Core.Core.HandoverJson(h);
        Assert.DoesNotContain("uiUnchecked", json);
        Assert.DoesNotContain("uiRequired", json);
        // A handover JSON stored before the keys existed still loads.
        Assert.Empty(Core.Core.ParseHandover(json).UiUnchecked);
    }

    [Theory]
    [InlineData("ui_unchecked: \"Sys/Web\"\n", "ui_unchecked must be a non-empty list of element ids")]
    [InlineData("ui_unchecked: []\n", "ui_unchecked must be a non-empty list of element ids")]
    [InlineData("ui_unchecked: [{a: 1}]\n", "ui_unchecked must be a non-empty list of element ids")]
    [InlineData("ui_required: maybe\n", "ui_required must be true or false")]
    [InlineData("ui_required: [true]\n", "ui_required must be true or false")]
    public async Task A_malformed_key_is_a_reader_error(string line, string message)
    {
        var e = await Assert.ThrowsAsync<FactoryRejectedException>(async () => await Load(await WithManifest(line)));
        Assert.Contains(e.Errors, m => m.Contains(message));
    }

    // ---- the shared rule, check and run start ----

    [Fact]
    public async Task Check_warns_and_names_the_elements()
    {
        var r = await HandoverCheck.RunAsync(new HandoverCheck.Input(await WithManifest("ui_unchecked: [\"Sys/Web\", \"Sys/Admin\"]\n"), null, null, null, null, []), NoEnv, default);
        var w = Assert.Single(r.Warnings, i => i.Code == HandoverChecks.UiContractMissing);
        Assert.Equal("UI checks will not run: the handover has no UI contract for Sys/Web, Sys/Admin", w.Message);
        Assert.Equal("In designc: add the screen spec for these elements, then freeze again.", w.Fix);
        Assert.DoesNotContain(r.Errors, i => i.Code == HandoverChecks.UiContractMissing);
    }

    [Fact]
    public async Task Check_refuses_when_the_registry_requires_UI()
    {
        var r = await HandoverCheck.RunAsync(new HandoverCheck.Input(await WithManifest("ui_unchecked: [\"Sys/Web\"]\nui_required: true\n"), null, null, null, null, []), NoEnv, default);
        Assert.False(r.Ok);
        var e = Assert.Single(r.Errors, i => i.Code == HandoverChecks.UiContractMissing);
        Assert.Equal("UI is required by the registry, but the handover has no UI contract for Sys/Web", e.Message);
        Assert.Contains("add the screen spec", e.Fix);
        Assert.DoesNotContain(r.Warnings, i => i.Code == HandoverChecks.UiContractMissing);
    }

    [Fact]
    public async Task Partial_coverage_is_judged_by_ui_unchecked_not_by_whether_there_are_screens()
    {
        var b = await Load(Copy());
        var text = new UiText("ui/specs/home.json", "00", "{}");
        var screen = new UiScreen("home", "Home", "src/Home.tsx", text, text, FSharpList<UiText>.Empty, FSharpList<Tuple<string, string>>.Empty, FSharpOption<string>.None, FSharpList<UiHoldoutCase>.Empty, FSharpList<string>.Empty, FSharpOption<string>.None, FSharpList<UiPath>.Empty, FSharpList<string>.Empty, FSharpList<UiText>.Empty, FSharpOption<string>.None, FSharpOption<UiMachineInfo>.None, FSharpOption<UiLayoutPlan>.None);
        var partial = With(b, ["Sys/Admin"], false);
        partial = new Handover(partial.Id, partial.Digest, partial.Elements, partial.Decisions, partial.ProtectedPaths, partial.EventVocabulary, partial.Relationships, partial.AcceptanceSpecs,
            partial.WorkItem, partial.DesignTokens, partial.DesignVersion, partial.AcceptanceCriteria, partial.LoopSpecs, partial.References, partial.Contracts, partial.Uncovered, partial.ApiContracts,
            partial.RequirementRisk, partial.RequirementDataClass, ListModule.OfSeq([screen]), partial.Tests, partial.ScenarioTests, partial.ScenarioSkipped, partial.Interfaces, partial.ApiContractTexts,
            partial.Dependencies, partial.ApiScenarios, partial.Entities, partial.PropertyTests, partial.Change, partial.Units, partial.UiUnchecked, partial.UiRequired, partial.PObserve, null, partial.Invariants, partial.RelationshipDesigns, partial.EventContracts);
        Assert.False(partial.Ui.IsEmpty);

        var file = Path.Combine(Path.GetTempPath(), "s2-uiskipped-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            await File.WriteAllTextAsync(file, Core.Core.HandoverJson(partial));
            var r = await HandoverCheck.RunAsync(new HandoverCheck.Input(file, null, null, null, null, []), NoEnv, default);
            Assert.Equal("UI checks will not run: the handover has no UI contract for Sys/Admin", Assert.Single(r.Warnings, i => i.Code == HandoverChecks.UiContractMissing).Message);
        }
        finally { File.Delete(file); }
        Assert.Null(HandoverChecks.UiContract(With(b, [], false)));
    }

    [Fact]
    public async Task Absent_keys_give_no_issue()
    {
        var r = await HandoverCheck.RunAsync(new HandoverCheck.Input(await WithManifest(""), null, null, null, null, []), NoEnv, default);
        Assert.DoesNotContain(r.Warnings.Concat(r.Errors), i => i.Code == HandoverChecks.UiContractMissing);
    }

    [Fact]
    public async Task Run_start_warns_with_the_text_check_uses()
    {
        var h = With(await Load(Copy()), ["Sys/Web"], false);
        var log = new StringWriter();
        CliOptions.RequireUiContract(h, log);
        Assert.Equal("warning: UI checks will not run: the handover has no UI contract for Sys/Web", log.ToString().Trim());
    }

    [Fact]
    public async Task Run_start_refuses_when_required_and_says_nothing_when_nothing_is_unchecked()
    {
        var b = await Load(Copy());
        var e = Assert.Throws<FactoryRejectedException>(() => CliOptions.RequireUiContract(With(b, ["Sys/Web"], true), new StringWriter()));
        Assert.Contains("UI is required by the registry, but the handover has no UI contract for Sys/Web. In designc: add the screen spec for these elements, then freeze again.", e.Errors);
        var quiet = new StringWriter();
        CliOptions.RequireUiContract(With(b, [], true), quiet);
        Assert.Equal("", quiet.ToString());
    }

    // ---- the ledger row, once per run ----

    private sealed class NoHuman : IHumanChannel
    {
        public Task<MergeApprovalResponse> ApproveAsync(MergeApprovalRequest request, CancellationToken ct) => throw new InvalidOperationException("no approval expected");
    }

    // No code areas: the run ends at preflight, before any model call, after the row.
    private static Handover Unchecked(Handover b) =>
        With(new Handover(b.Id, b.Digest, ListModule.OfSeq(b.Elements.Select(e => new ElementSpec(e.Id, e.Name, ListModule.Empty<PathPattern>(), e.Risk, e.InScope, e.Repo, e.Why, e.Gaps, e.Kind))),
            b.Decisions, b.ProtectedPaths, b.EventVocabulary, b.Relationships, b.AcceptanceSpecs, b.WorkItem, b.DesignTokens, b.DesignVersion, b.AcceptanceCriteria,
            b.LoopSpecs, b.References, b.Contracts, b.Uncovered, b.ApiContracts, b.RequirementRisk, b.RequirementDataClass, b.Ui, b.Tests, b.ScenarioTests,
            b.ScenarioSkipped, b.Interfaces, b.ApiContractTexts, b.Dependencies, b.ApiScenarios, b.Entities, b.PropertyTests, b.Change, b.Units, b.UiUnchecked, b.UiRequired, b.PObserve, null, b.Invariants, b.RelationshipDesigns, b.EventContracts),
            ["Fares Platform/Fares Web"], false);

    [Fact]
    public async Task The_row_is_written_once_per_run_and_not_again_on_resume_and_no_model_is_called()
    {
        var model = new ScriptedChatClient();
        using var h = await TeamHarness.CreateAsync(model, new Limits(8, 3), shapeHandover: Unchecked);
        var start = new StartRun(TeamHarness.RunId, h.WriteHandoverJson());

        await WorkflowHost.RunAsync(S2Workflow.Build(h.Services), start, new NoHuman(), default);
        await WorkflowHost.RunAsync(S2Workflow.Build(h.Services), start, new NoHuman(), default); // resume

        var row = Assert.Single(h.Rows(LedgerKinds.UiSkipped));
        using var doc = JsonDocument.Parse(row.Payload!);
        Assert.Equal(["Fares Platform/Fares Web"], doc.RootElement.GetProperty("elements").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal("no_contract", doc.RootElement.GetProperty("reason").GetString());
        Assert.Empty(model.Requests);
    }

    [Fact]
    public async Task A_handover_without_the_keys_writes_no_row()
    {
        var model = new ScriptedChatClient();
        using var h = await TeamHarness.CreateAsync(model, new Limits(8, 3), shapeHandover: b => With(Unchecked(b), [], false));
        await WorkflowHost.RunAsync(S2Workflow.Build(h.Services), new StartRun(TeamHarness.RunId, h.WriteHandoverJson()), new NoHuman(), default);
        Assert.Empty(h.Rows(LedgerKinds.UiSkipped));
    }

    // ---- registry projection and the report ----

    [Fact]
    public void The_row_projects_to_the_registry_pipeline_stream_and_shows_in_the_report()
    {
        var payload = JsonSerializer.Serialize(new { elements = new[] { "Sys/Web", "Sys/Admin" }, reason = "no_contract" });
        var ledgerRow = new LedgerEvent("run-1", "S2", "start", LedgerKinds.UiSkipped, Payload: payload) { Ts = DateTimeOffset.FromUnixTimeSeconds(100) };
        var rows = RegistryLedgerProjector.Project([ledgerRow], new HandoverRef("h-1", [], "W-1"), new Limits(8, 3));
        var projected = Assert.Single(rows, r => r.Line.Contains("\"kind\":\"ui_skipped\""));
        Assert.Equal("pipeline.jsonl", projected.Stream);
        using var doc = JsonDocument.Parse(projected.Line);
        Assert.Equal(["Sys/Web", "Sys/Admin"], doc.RootElement.GetProperty("elements").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal("no_contract", doc.RootElement.GetProperty("reason").GetString());
        Assert.Equal("W-1", doc.RootElement.GetProperty("item").GetString());
        Assert.Equal(projected.EventId, RegistryLedgerProjector.Project([ledgerRow], new HandoverRef("h-1", [], "W-1"), new Limits(8, 3)).Single(r => r.Line.Contains("ui_skipped")).EventId);
        Assert.Contains("Sys/Web, Sys/Admin", HandoverChecks.UiSkippedSection([ledgerRow]));
        Assert.Null(HandoverChecks.UiSkippedSection([]));
    }
}
