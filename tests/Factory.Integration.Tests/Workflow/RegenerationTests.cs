using System.Text.Json;
using System.Text.Json.Nodes;
using Factory.Core;
using Factory.Harness;
using Factory.Integration.Tests.Support;
using Factory.S2;
using Xunit;
using static Factory.Integration.Tests.Support.ScriptedChatClient;

namespace Factory.Integration.Tests.Workflow;

using Core = Factory.Core.Core;

/// The regeneration drill: a decision changes in Designc, the handover is re-frozen, and a run
/// `--since` the previous one re-runs only the tasks on the elements that decision binds.
public class RegenerationTests
{
    private const string PreviousRun = "run-prev";

    private sealed class ApprovingHuman : IHumanChannel
    {
        public Task<MergeApprovalResponse> ApproveAsync(MergeApprovalRequest request, CancellationToken ct) =>
            Task.FromResult(new MergeApprovalResponse(request.RunId, true, "test-approver"));
    }

    /// T-001 on Bookings DB proves D-0001; T-002 on Fares API is bound by no decision.
    private static string PlanFor(Handover h) => JsonSerializer.Serialize(new
    {
        handover = new { id = h.Id, digest = h.Digest },
        tasks = new object[]
        {
            new
            {
                id = "T-001", title = "Add BookingStatus", instructions = "Add the BookingStatus enum.",
                elements = new[] { "Fares Platform/Bookings DB" },
                writes = new[] { "src/Fares.Data/**" }, testWrites = new[] { "tests/Fares.Data.Tests/**" },
                dependsOn = Array.Empty<string>(), covers = new[] { "D-0001" },
                verify = new[] { new { name = "file exists", kind = "invariant", run = $"sh {TeamHarness.BookingStatusTest}", timeoutSeconds = 30 } },
            },
            new
            {
                id = "T-002", title = "Expose booking status", instructions = "Return the status from the API.",
                elements = new[] { "Fares Platform/Fares API" },
                writes = new[] { "src/Fares.Api/**" }, testWrites = new[] { "tests/Fares.Api.Tests/**" },
                dependsOn = new[] { "T-001" }, covers = Array.Empty<string>(),
                verify = new[] { new { name = "api exists", kind = "invariant", run = "sh tests/Fares.Api.Tests/status.sh", timeoutSeconds = 30 } },
            },
        },
    });

    [Fact]
    public async Task A_changed_decision_re_runs_only_the_bound_elements_tasks()
    {
        var model = new ScriptedChatClient();
        using var h = await TeamHarness.CreateAsync(model, new Limits(8, 3));

        // The previous run, as it left its run directory: the handover it ran and its plan.
        var previousDir = Directory.CreateDirectory(Path.Combine(h.StateDir, "runs", PreviousRun)).FullName;
        await File.WriteAllTextAsync(Path.Combine(previousDir, "handover.json"), Core.HandoverJson(h.Handover));
        await File.WriteAllTextAsync(Path.Combine(previousDir, "plan.json"), PlanFor(h.Handover));

        // Designc: D-0001's statement changes and the handover is re-frozen (new digest).
        var before = h.Handover;
        var refrozen = new Handover(before.Id, "sha256:refrozen", before.Elements,
            Core.ToList(before.Decisions.Select(d => new BoundDecision(d.Id, d.Statement + " Retry once on conflict.", d.Binds, d.Checks))),
            before.ProtectedPaths, before.EventVocabulary, before.Relationships, before.AcceptanceSpecs, before.WorkItem, before.DesignTokens,
            before.DesignVersion, before.AcceptanceCriteria, before.LoopSpecs, before.References, before.Contracts, before.Uncovered, before.ApiContracts, before.RequirementRisk, before.RequirementDataClass, before.Ui, before.Tests, before.ScenarioTests, before.ScenarioSkipped, before.Interfaces, before.ApiContractTexts, null, before.ApiScenarios, before.Entities, before.PropertyTests, Microsoft.FSharp.Core.FSharpOption<string>.None, Microsoft.FSharp.Collections.FSharpList<Factory.Core.HandoverUnit>.Empty, Microsoft.FSharp.Collections.FSharpList<string>.Empty, false, Microsoft.FSharp.Collections.FSharpList<Factory.Core.PObserveSpec>.Empty, null, Microsoft.FSharp.Collections.FSharpList<Factory.Core.ModelInvariant>.Empty, before.RelationshipDesigns, before.EventContracts);
        var handoverPath = Path.Combine(h.StateDir, "refrozen.json");
        await File.WriteAllTextAsync(handoverPath, Core.HandoverJson(refrozen));

        // No planner call: the previous plan is reused. Only T-001's turns are scripted.
        model.Enqueue(
            Say("Approach: add BookingStatus.cs"),
            Call("declare_done", new { summary = "test already on main" }), Say("done"),
            Call("write_file", new { path = "src/Fares.Data/BookingStatus.cs", content = "public enum BookingStatus { Draft }\n" }),
            Call("declare_done", new { summary = "added BookingStatus" }),
            Say("done"));

        var result = await WorkflowHost.RunAsync(S2Workflow.Build(h.Services),
            new StartRun(TeamHarness.RunId, handoverPath, Since: PreviousRun), new ApprovingHuman(), default);

        Assert.True(result?.Status == "ready_for_review", $"{result?.Status}: {result?.Detail}"); // the default policy, review: the run ends at the PR
        Assert.Equal(0, model.Remaining);

        var regeneration = Assert.Single(h.Rows(LedgerKinds.Plan), e => e.Stage == "regenerate");
        Assert.Equal("1 of 2 tasks re-run", regeneration.Outcome);
        Assert.Contains("D-0001", regeneration.Payload);

        Assert.Contains(h.Rows(LedgerKinds.TaskEvent), e => e.TaskId == "T-001");
        Assert.DoesNotContain(h.Rows(LedgerKinds.TaskEvent), e => e.TaskId == "T-002");
        Assert.DoesNotContain(h.Rows(LedgerKinds.Turn), e => e.TaskId == "T-002");
        Assert.Single(h.Rows(LedgerKinds.Dispatch), e => e.TaskId == "T-002" && e.Outcome == "carried");
    }

    [Fact]
    public async Task A_repair_run_re_runs_only_the_tasks_the_failed_integration_blames()
    {
        var model = new ScriptedChatClient();
        using var h = await TeamHarness.CreateAsync(model, new Limits(8, 3));

        var previousDir = Directory.CreateDirectory(Path.Combine(h.StateDir, "runs", PreviousRun)).FullName;
        await File.WriteAllTextAsync(Path.Combine(previousDir, "handover.json"), Core.HandoverJson(h.Handover));
        await File.WriteAllTextAsync(Path.Combine(previousDir, "plan.json"), PlanFor(h.Handover));

        // The failed run's integration verify blamed T-001 for a frozen spec; T-002 is not named.
        await h.Services.Ledger.AppendAsync(new LedgerEvent(PreviousRun, "S2", "integration_verify", LedgerKinds.UiAcceptanceFailed,
            TaskId: "T-001", Element: "Fares Platform/Bookings DB", Outcome: "failed",
            Payload: JsonSerializer.Serialize(new { ac = "AC-1", spec = "tests/acceptance/bookings.spec.ts", commit = "abc1234", trace = "expected Draft" })));

        var repair = await Repair.FromFailedRunAsync(h.Services, PreviousRun, default);
        Assert.NotNull(repair);
        Assert.Equal(["T-001"], repair.Feedback.Keys);
        Assert.Contains("tests/acceptance/bookings.spec.ts", repair.Feedback["T-001"]);
        Assert.Contains("expected Draft", repair.Feedback["T-001"]);
        Directory.CreateDirectory(h.Services.Settings.Workspace.RunDir(TeamHarness.RunId));
        await File.WriteAllTextAsync(h.Services.Settings.Workspace.RepairPath(TeamHarness.RunId), JsonSerializer.Serialize(repair));

        model.Enqueue(
            Say("Approach: add BookingStatus.cs"),
            Call("declare_done", new { summary = "test already on main" }), Say("done"),
            Call("write_file", new { path = "src/Fares.Data/BookingStatus.cs", content = "public enum BookingStatus { Draft }\n" }),
            Call("declare_done", new { summary = "added BookingStatus" }),
            Say("done"));

        var handoverPath = Path.Combine(h.StateDir, "same.json");
        await File.WriteAllTextAsync(handoverPath, Core.HandoverJson(h.Handover));
        var result = await WorkflowHost.RunAsync(S2Workflow.Build(h.Services),
            new StartRun(TeamHarness.RunId, handoverPath, Since: PreviousRun), new ApprovingHuman(), default);

        Assert.True(result?.Status == "ready_for_review", $"{result?.Status}: {result?.Detail}");
        var regeneration = Assert.Single(h.Rows(LedgerKinds.Plan), e => e.Stage == "regenerate");
        Assert.Equal($"repair of {PreviousRun}: 1 of 2 tasks re-run", regeneration.Outcome);
        Assert.DoesNotContain(h.Rows(LedgerKinds.TaskEvent), e => e.TaskId == "T-002");
        Assert.Single(h.Rows(LedgerKinds.Dispatch), e => e.TaskId == "T-002" && e.Outcome == "carried");
    }

    /// The previous run as it left its directory, and the re-frozen handover written with `edit` applied to its JSON.
    private static async Task<string> PreviousRunAndRefreezeAsync(TeamHarness h, Action<JsonNode> edit)
    {
        var previousDir = Directory.CreateDirectory(Path.Combine(h.StateDir, "runs", PreviousRun)).FullName;
        await File.WriteAllTextAsync(Path.Combine(previousDir, "handover.json"), Core.HandoverJson(h.Handover));
        await File.WriteAllTextAsync(Path.Combine(previousDir, "plan.json"), PlanFor(h.Handover));
        var node = JsonNode.Parse(Core.HandoverJson(h.Handover))!;
        node["digest"] = "sha256:refrozen";
        edit(node);
        var path = Path.Combine(h.StateDir, "refrozen.json");
        await File.WriteAllTextAsync(path, node.ToJsonString());
        return path;
    }

    [Fact]
    public async Task A_changed_element_re_runs_its_tasks_and_the_reasons_are_recorded()
    {
        var model = new ScriptedChatClient();
        using var h = await TeamHarness.CreateAsync(model, new Limits(8, 3));
        var handoverPath = await PreviousRunAndRefreezeAsync(h, node =>
        {
            var bookings = node["elements"]!.AsArray().First(e => e!["id"]!.GetValue<string>() == "Fares Platform/Bookings DB")!;
            bookings["why"] = "Bookings are now kept for seven years.";
        });
        model.Enqueue(
            Say("Approach: add BookingStatus.cs"),
            Call("declare_done", new { summary = "test already on main" }), Say("done"),
            Call("write_file", new { path = "src/Fares.Data/BookingStatus.cs", content = "public enum BookingStatus { Draft }\n" }),
            Call("declare_done", new { summary = "added BookingStatus" }),
            Say("done"));

        var result = await WorkflowHost.RunAsync(S2Workflow.Build(h.Services),
            new StartRun(TeamHarness.RunId, handoverPath, Since: PreviousRun), new ApprovingHuman(), default);

        Assert.True(result?.Status == "ready_for_review", $"{result?.Status}: {result?.Detail}");
        var regeneration = Assert.Single(h.Rows(LedgerKinds.Plan), e => e.Stage == "regenerate");
        Assert.Equal("1 of 2 tasks re-run", regeneration.Outcome);
        Assert.Contains("\"input\":\"element\"", regeneration.Payload);
        Assert.Contains("Fares Platform/Bookings DB (why changed)", regeneration.Payload);
        Assert.DoesNotContain(h.Rows(LedgerKinds.TaskEvent), e => e.TaskId == "T-002");
    }

    [Fact]
    public async Task An_element_added_since_the_earlier_run_redrafts_the_plan_and_runs_every_task()
    {
        var model = new ScriptedChatClient();
        using var h = await TeamHarness.CreateAsync(model, new Limits(8, 3));
        var handoverPath = await PreviousRunAndRefreezeAsync(h, node =>
        {
            var extra = JsonNode.Parse(node["elements"]!.AsArray()[0]!.ToJsonString())!;
            extra["id"] = "Fares Platform/New Thing";
            extra["name"] = "New Thing";
            node["elements"]!.AsArray().Add(extra);
        });
        model.Enqueue(Say("x"), Say("x")); // the planner is asked (no earlier plan is reused); it gives up, which is all this test needs

        var result = await WorkflowHost.RunAsync(S2Workflow.Build(h.Services),
            new StartRun(TeamHarness.RunId, handoverPath, Since: PreviousRun), new ApprovingHuman(), default);

        Assert.Equal("plan_rejected", result!.Status);
        Assert.NotEmpty(model.Requests);
        var redraft = Assert.Single(h.Rows(LedgerKinds.Plan), e => e.Stage == "regenerate");
        Assert.StartsWith("redraft:", redraft.Outcome);
        Assert.Contains("element Fares Platform/New Thing was added", redraft.Payload);
        Assert.False(File.Exists(h.Services.Settings.Workspace.SincePath(TeamHarness.RunId)), "no earlier plan is carried");
        Assert.Null(RunFiles.Rerun(h.Services.Settings, TeamHarness.RunId));
    }

    [Fact]
    public void A_regeneration_file_from_an_earlier_factory_loads_without_reasons()
    {
        var old = JsonSerializer.Deserialize<RegenerationFile>("""{"Since":"r1","Changed":["D-0001"],"Rerun":["T-001"]}""")!;
        Assert.Null(old.Reasons);
        var now = JsonSerializer.Deserialize<RegenerationFile>(JsonSerializer.Serialize(
            new RegenerationFile("r1", [], ["T-001"], [new RerunReasonFile("element", "E changed", ["T-001"])])))!;
        Assert.Equal("element", Assert.Single(now.Reasons!).Input);
        Assert.Contains("\"input\":\"element\"", JsonSerializer.Serialize(now));
    }
}
