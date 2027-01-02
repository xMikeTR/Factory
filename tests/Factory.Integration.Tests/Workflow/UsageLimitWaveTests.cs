using System.Text.Json;
using Factory.Core;
using Factory.Harness;
using Factory.Integration.Tests.Support;
using Factory.S2;
using Microsoft.Extensions.AI;
using Microsoft.FSharp.Collections;
using Microsoft.FSharp.Core;
using Xunit;
using static Factory.Integration.Tests.Support.ScriptedChatClient;
using static Factory.Integration.Tests.Support.TaskAwareModel;

namespace Factory.Integration.Tests.Workflow;

/// The usage limit in a wave of two teams: whatever the other team did in the same wave survives the stop, and a resume
/// under the same run id (with a model that works again) goes on without redoing it or losing it.
public class UsageLimitWaveTests
{
    private const string Run = TeamHarness.RunId;
    private const string Db = "Fares Platform/Bookings DB";
    private const string Api = "Fares Platform/Fares API";
    private const string One = "src/Fares.Data/one.txt";
    private const string Two = "src/Fares.Api/two.txt";

    private sealed class Human : IHumanChannel
    {
        public Task<MergeApprovalResponse> ApproveAsync(MergeApprovalRequest request, CancellationToken ct) => Task.FromResult(new MergeApprovalResponse(request.RunId, true, "t"));
    }

    private static HandoverUnit Unit(string id, int order, params string[] touches) =>
        new(id, "item", order, FSharpOption<string>.None, FSharpList<string>.Empty, FSharpList<string>.Empty, FSharpList<string>.Empty, ListModule.OfSeq(touches));

    private static Handover Change(Handover b, params HandoverUnit[] units) =>
        new(b.Id, b.Digest, b.Elements, b.Decisions, b.ProtectedPaths, b.EventVocabulary, b.Relationships, b.AcceptanceSpecs, b.WorkItem, b.DesignTokens, b.DesignVersion,
            b.AcceptanceCriteria, b.LoopSpecs, b.References, b.Contracts, b.Uncovered, b.ApiContracts, b.RequirementRisk, b.RequirementDataClass, b.Ui, b.Tests,
            b.ScenarioTests, b.ScenarioSkipped, b.Interfaces, b.ApiContractTexts, b.Dependencies, b.ApiScenarios, b.Entities, b.PropertyTests,
            FSharpOption<string>.Some("orders-module"), ListModule.OfSeq(units), FSharpList<string>.Empty, false, FSharpList<Factory.Core.PObserveSpec>.Empty, null, Microsoft.FSharp.Collections.FSharpList<Factory.Core.ModelInvariant>.Empty, b.RelationshipDesigns, b.EventContracts);

    private static string PlanOf(Handover h) => JsonSerializer.Serialize(new
    {
        handover = new { id = h.Id, digest = h.Digest },
        tasks = new object[]
        {
            new { id = "T-001", title = "first", instructions = "i", elements = new[] { Db }, writes = new[] { "src/Fares.Data/**" }, testWrites = new[] { "tests/Fares.Data.Tests/**" },
                  dependsOn = Array.Empty<string>(), covers = new[] { "D-0001" }, verify = new[] { new { name = "has one", kind = "invariant", run = "sh tests/Fares.Data.Tests/one.sh", timeoutSeconds = 30 } } },
            new { id = "T-002", title = "second", instructions = "i", elements = new[] { Api }, writes = new[] { "src/Fares.Api/**" }, testWrites = new[] { "tests/Fares.Api.Tests/**" },
                  dependsOn = Array.Empty<string>(), covers = Array.Empty<string>(), verify = new[] { new { name = "has two", kind = "invariant", run = "sh tests/Fares.Api.Tests/two.sh", timeoutSeconds = 30 } } },
        },
    });

    /// A change of one unit with two tasks on two teams in one wave (a wave only ever holds one unit, so a mixed wave is one unit's two teams). `T-002` can be made impossible to pass.
    private sealed class Fixture(TeamHarness h, TaskAwareModel model, string handoverPath) : IDisposable
    {
        public TeamHarness H => h;
        public TaskAwareModel Model => model;
        public static async Task<Fixture> CreateAsync(Limits? limits = null, string? neverPasses = null)
        {
            var model = new TaskAwareModel();
            var h = await TeamHarness.CreateAsync(model, limits ?? new Limits(8, 3), seedRepo: repo =>
            {
                Directory.CreateDirectory(Path.Combine(repo, "tests", "Fares.Api.Tests"));
                File.WriteAllText(Path.Combine(repo, "tests", "Fares.Data.Tests", "one.sh"), neverPasses == "T-001" ? "test -f does-not-exist\n" : $"test -f {One}\n");
                File.WriteAllText(Path.Combine(repo, "tests", "Fares.Api.Tests", "two.sh"), neverPasses == "T-002" ? "test -f does-not-exist\n" : $"test -f {Two}\n");
            });
            var change = Change(h.Handover, Unit("u1", 1, Db, Api));
            var path = Path.Combine(h.StateDir, "change-handover.json");
            Directory.CreateDirectory(h.StateDir);
            await File.WriteAllTextAsync(path, Core.Core.HandoverJson(change));
            model.Planner(SubmitPlan(PlanOf(change)), Say("submitted"));
            return new Fixture(h, model, path);
        }

        public Task<RunFinished?> RunAsync() =>
            WorkflowHost.RunAsync(S2Workflow.Build(h.Services), new StartRun(Run, handoverPath, ResumeArgs: ["run", "--handover", "h.json", "--run-id", Run]), new Human(), default);

        public void Dispose() => h.Dispose();
    }

    /// The task's steps when it works: tests, then the file, then done.
    private static ChatResponse[] Works(string file, int attempts = 1, bool approached = false)
    {
        var steps = new List<ChatResponse>();
        if (!approached) steps.Add(Say("Approach: do it"));
        steps.AddRange([Call("declare_done", new { summary = "tests" }), Say("done")]);
        for (var i = 0; i < attempts; i++) steps.AddRange([Call("write_file", new { path = file, content = $"// {i}\n" }), Call("declare_done", new { summary = "done" }), Say("done")]);
        return [.. steps];
    }

    private static IEnumerable<string> Gates(Fixture f) =>
        f.H.Rows(LedgerKinds.UnitGate).Select(r => $"{JsonDocument.Parse(r.Payload!).RootElement.GetProperty("unit").GetString()}:{r.Outcome}");

    private static async Task<List<string>> CommitSubjects(Fixture f) =>
        [.. (await f.H.GitIn(f.H.Services.Git.IntegrationPath(Run), "log", "--format=%s")).Output.Split('\n', StringSplitOptions.RemoveEmptyEntries)];

    [Fact]
    public async Task Team_A_passes_and_team_B_hits_the_limit_then_a_resume_keeps_As_work_finishes_B_and_records_each_unit_gate_once()
    {
        using var f = await Fixture.CreateAsync();
        f.Model.ForTask("T-001", Works(One)).ForTask("T-002", Say("Approach: do it"), Limit);

        var parked = await f.RunAsync();

        Assert.Equal("parked", parked!.Status);
        Assert.Contains("usage limit was reached", parked.Detail);
        Assert.Equal(0, f.Model.Left("T-001"));
        Assert.Empty(f.H.Rows(LedgerKinds.UnitGate)); // the unit is not done while a team is cut off
        Assert.DoesNotContain(f.H.Rows(LedgerKinds.TaskEvent), r => r.Outcome == "Failed");
        var aCalls = f.Model.CallsFor("T-001");
        Assert.Single(f.H.Rows(LedgerKinds.TaskEvent), r => r.TaskId == "T-001" && r.Outcome == "Passed");

        // the limit resets: only B has anything left to do
        f.Model.ForTask("T-002", Works(Two, approached: true));
        var done = await f.RunAsync();

        Assert.True("ready_for_review" == done!.Status, done.Status + ": " + done.Detail);
        Assert.Equal(aCalls, f.Model.CallsFor("T-001"));                 // A was not asked again
        Assert.Equal(0, f.Model.Left("T-002"));
        Assert.Single(f.H.Rows(LedgerKinds.TaskEvent), r => r.TaskId == "T-001" && r.Outcome == "Passed");
        Assert.Single(f.H.Rows(LedgerKinds.TaskEvent), r => r.TaskId == "T-002" && r.Outcome == "Passed");
        Assert.DoesNotContain(f.H.Rows(LedgerKinds.TaskEvent), r => r.Outcome == "Failed");
        Assert.Equal(["u1:passed"], Gates(f));
        var log = await CommitSubjects(f);
        Assert.Single(log, l => l.StartsWith("T-001:"));
        Assert.Single(log, l => l.StartsWith("T-002:"));
        Assert.Empty(f.H.Rows(LedgerKinds.Checkpoint));
    }

    [Fact]
    public async Task Team_A_fails_and_team_B_hits_the_limit_the_park_says_so_and_the_resume_still_ends_in_the_unit_checkpoint()
    {
        using var f = await Fixture.CreateAsync(new Limits(8, 2), neverPasses: "T-001");
        f.Model.ForTask("T-001", Works(One, attempts: 2)).ForTask("T-002", Say("Approach: do it"), Limit);

        var parked = await f.RunAsync();

        Assert.Equal("parked", parked!.Status);
        Assert.Contains("usage limit was reached", parked.Detail);
        Assert.Contains("T-001", parked.Detail);                         // the failure is not lost: the stop says it
        Assert.Empty(f.H.Rows(LedgerKinds.UnitGate));
        Assert.Empty(f.H.Rows(LedgerKinds.Checkpoint));
        Assert.Single(f.H.Rows(LedgerKinds.TaskEvent), r => r.TaskId == "T-001" && r.Outcome == "Failed");
        Assert.DoesNotContain(f.H.Rows(LedgerKinds.TaskEvent), r => r.TaskId == "T-002" && r.Outcome == "Failed");
        var aCalls = f.Model.CallsFor("T-001");

        f.Model.ForTask("T-002", Works(Two, approached: true));
        var end = await f.RunAsync();

        Assert.Equal("checkpoint", end!.Status);
        Assert.Contains("unit u1 failed its gates", end.Detail);
        Assert.Contains("T-001", end.Detail);
        Assert.Equal(aCalls, f.Model.CallsFor("T-001"));                 // the failed task is not tried again under the same run id
        Assert.Equal(0, f.Model.Left("T-002"));
        Assert.Single(f.H.Rows(LedgerKinds.TaskEvent), r => r.TaskId == "T-001" && r.Outcome == "Failed");
        Assert.Single(f.H.Rows(LedgerKinds.TaskEvent), r => r.TaskId == "T-002" && r.Outcome == "Passed");
        Assert.Equal(["u1:failed"], Gates(f));
        Assert.Single(f.H.Rows(LedgerKinds.Checkpoint));
    }

    private static ChatResponse AsksForADecision() => Call("raise_needs_decision", new
    {
        question = "Is one status enough?",
        options = new[] { new { id = "A", summary = "One", consequence = "one status" }, new { id = "B", summary = "Two", consequence = "two statuses" } },
        recommended = "A",
    });

    private static string[] PipelineLines(Fixture f) =>
        File.Exists(Path.Combine(f.H.Services.Settings.Workspace.RegistryPath, "ledger", "pipeline.jsonl"))
            ? File.ReadAllLines(Path.Combine(f.H.Services.Settings.Workspace.RegistryPath, "ledger", "pipeline.jsonl")) : [];

    [Fact]
    public async Task Team_A_needs_a_decision_and_team_B_hits_the_limit_the_decision_is_raised_once_and_survives_the_resume()
    {
        using var f = await Fixture.CreateAsync();
        Directory.CreateDirectory(f.H.Services.Settings.Workspace.RegistryPath);
        f.Model.ForTask("T-001", Say("Approach: do it"), AsksForADecision(), Say("blocked")).ForTask("T-002", Say("Approach: do it"), Limit);

        var parked = await f.RunAsync();

        Assert.Equal("parked", parked!.Status);
        Assert.Contains("usage limit was reached", parked.Detail);
        Assert.Contains("ND-0001", parked.Detail);                        // the open decision is not hidden behind the limit
        Assert.Single(PipelineLines(f), l => l.Contains("\"kind\":\"needs_decision\"") && l.Contains("\"id\":\"ND-0001\""));
        Assert.Empty(f.H.Rows(LedgerKinds.UnitGate));
        Assert.DoesNotContain(f.H.Rows(LedgerKinds.TaskEvent), r => r.Outcome == "Failed");
        var aCalls = f.Model.CallsFor("T-001");

        // the limit resets: B finishes, A is still waiting for designc, on the same ND
        f.Model.ForTask("T-002", Works(Two, approached: true));
        var waiting = await f.RunAsync();

        Assert.Equal("parked", waiting!.Status);
        Assert.Equal("ND-0001", waiting.Detail);
        Assert.Equal(aCalls, f.Model.CallsFor("T-001"));
        Assert.Equal(0, f.Model.Left("T-002"));
        Assert.Single(f.H.Rows(LedgerKinds.TaskEvent), r => r.TaskId == "T-002" && r.Outcome == "Passed");
        Assert.Empty(f.H.Rows(LedgerKinds.UnitGate));                      // A's task is still open
        Assert.Single(PipelineLines(f), l => l.Contains("\"kind\":\"needs_decision\""));

        // designc answers; A goes on from its answer and the unit closes once
        Directory.CreateDirectory(Path.Combine(f.H.Services.Settings.Workspace.RegistryPath, "ledger"));
        await File.WriteAllTextAsync(Path.Combine(f.H.Services.Settings.Workspace.RegistryPath, "ledger", "designc.jsonl"),
            """{"kind":"needs_decision_resolved","id":"ND-0001","by":"designer","schema_version":1,"event_id":"e-1","ts":1791500000000,"payload":{"option":"A","note":"one is enough"}}""" + "\n");
        f.Model.ForTask("T-001", Call("declare_done", new { summary = "tests" }), Say("done"),
            Call("write_file", new { path = One, content = "// 1\n" }), Call("declare_done", new { summary = "done" }), Say("done"));
        var done = await f.RunAsync();

        // past the wave and past the decision (this fixture has no P project, so the later integration check is not the point here)
        Assert.NotEqual("parked", done!.Status);
        Assert.Equal(0, f.Model.Left("T-001"));
        Assert.Equal(["u1:passed"], Gates(f));
        Assert.Single(PipelineLines(f), l => l.Contains("\"kind\":\"needs_decision\"") && l.Contains("\"status\":\"open\""));    // raised once
        Assert.Single(PipelineLines(f), l => l.Contains("\"kind\":\"needs_decision\"") && l.Contains("\"status\":\"resolved\""));  // resolved once
        Assert.DoesNotContain(PipelineLines(f), l => l.Contains("ND-0002"));
        Assert.DoesNotContain(f.H.Rows(LedgerKinds.TaskEvent), r => r.Outcome == "Failed");
    }

    [Fact]
    public async Task The_limit_after_a_task_was_implemented_and_verified_but_before_its_review_keeps_the_work_and_the_resume_goes_on_to_the_review()
    {
        using var f = await Fixture.CreateAsync();
        f.H.Reviewer.ThrowOnceFor("T-001", new ModelUsageLimitException("claude reported an error: You've hit your 5-hour limit", TaskAwareModel.ResetsText));
        f.Model.ForTask("T-001", Works(One)).ForTask("T-002", Works(Two));

        var parked = await f.RunAsync();

        Assert.Equal("parked", parked!.Status);
        Assert.Contains("usage limit was reached", parked.Detail);
        Assert.Equal(0, f.Model.Left("T-001"));                           // implemented and verified before the stop
        Assert.Single(f.H.Rows(LedgerKinds.Verify), r => r.TaskId == "T-001" && r.Stage == "verify");
        Assert.DoesNotContain(f.H.Rows(LedgerKinds.TaskEvent), r => r.Outcome == "Failed");
        Assert.Empty(f.H.Rows(LedgerKinds.UnitGate));
        var tCalls = f.Model.CallsFor("T-001");
        var worktree = f.H.Services.Git.IntegrationPath(Run);
        Assert.Equal("", (await f.H.GitIn(worktree, "status", "--porcelain")).Output.Trim());   // the integration branch is clean, so a restart works

        var done = await f.RunAsync();

        Assert.Equal("ready_for_review", done!.Status);
        Assert.Equal(tCalls, f.Model.CallsFor("T-001"));                  // not implemented again: the model is not asked
        Assert.Single(f.H.Rows(LedgerKinds.Verify), r => r.TaskId == "T-001" && r.Stage == "verify");
        Assert.Equal(2, f.H.Reviewer.Requests.Count(r => r.TaskId == "T-001"));                    // the stopped review and the resumed one
        Assert.Single(f.H.Rows(LedgerKinds.TaskEvent), r => r.TaskId == "T-001" && r.Outcome == "Passed");
        Assert.Single(f.H.Rows(LedgerKinds.TaskEvent), r => r.TaskId == "T-002" && r.Outcome == "Passed");
        Assert.Equal(["u1:passed"], Gates(f));
        var log = await CommitSubjects(f);
        Assert.Single(log, l => l.StartsWith("T-001:"));
        Assert.Single(log, l => l.StartsWith("T-002:"));
        Assert.Equal("// 0\n", await File.ReadAllTextAsync(Path.Combine(worktree, One)));
    }
}
