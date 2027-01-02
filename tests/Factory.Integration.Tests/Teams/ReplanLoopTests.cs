using System.Text.Json;
using Factory.Core;
using Factory.Harness;
using Factory.Harness.Policy;
using Factory.Integration.Tests.Support;
using Factory.S2;
using Factory.S2.Teams;
using Microsoft.Extensions.AI;
using Microsoft.FSharp.Collections;
using Xunit;
using static Factory.Integration.Tests.Support.ScriptedChatClient;

namespace Factory.Integration.Tests.Teams;

using Core = Factory.Core.Core;

/// A real run planned on every turn after its second failed verify until the turn budget ran out, so the implementer
/// never got the third attempt. At most one plan turn per failed verify, for any configurator, and the history survives a restart.
public class ReplanLoopTests
{
    private static readonly IReadOnlyDictionary<string, DecisionAnswer> NoAnswers = new Dictionary<string, DecisionAnswer>();
    private const string NewFile = "src/Fares.Data/BookingStatus.cs";
    private const string Other = "src/Fares.Data/Other.cs";
    private static PlannedTask T001() => Plans.Task("T-001", Plans.Auto("file exists", $"test -f {NewFile}"));

    /// A router that asks to plan on every turn once verify has failed twice, as the heuristic used to.
    private sealed class AlwaysReplan : IConfigurator
    {
        public ValueTask<ConfiguratorDecision> DecideAsync(TurnContext ctx, CancellationToken ct = default) =>
            ValueTask.FromResult(ctx is { LastVerifyFailed: true, VerifyAttempts: >= 2 }
                ? new ConfiguratorDecision(TurnKind.Plan, ModelTier.Small, "verify failed repeatedly; re-plan", "router", 0.9)
                : new ConfiguratorDecision(TurnKind.Act, ModelTier.Standard, "routine", "router", 0.9));
    }

    /// A model script from single responses and runs of them.
    private static ScriptedChatClient Script(params object[] parts) =>
        new(parts.SelectMany(p => p is ChatResponse[] many ? many : [(ChatResponse)p]).ToArray());

    private static ChatResponse[] WriteAndDone(string path, string content) =>
        [Call("write_file", new { path, content }), Call("declare_done", new { summary = "done" }), Say("done")];

    /// The same services over the same ledger, repo and worktrees, but another model, limits and configurator (a restarted process).
    private static FactoryServices Restarted(TeamHarness h, ScriptedChatClient model, Limits limits, IConfigurator configurator) =>
        new(h.Services.Settings with { Tasks = h.Services.Settings.Tasks with { TaskLimits = limits } }, h.Ledger, new FactoryAgents((_, _) => model, new RoleAllowListPolicy(), h.Ledger),
            configurator, h.Services.Git, h.Services.Verify, h.Services.Sandboxes, h.Services.PullRequests, h.Reviewer, h.Mutation);

    private static ScriptedChatClient VerifyFailsTwiceThenPlanThenPass() => Script(
        Say("Approach: add BookingStatus.cs"),
        Call("declare_done", new { summary = "verify block already fails" }), Say("done"),
        WriteAndDone(Other, "// 1\n"),
        WriteAndDone(Other, "// 2\n"),
        Say("Approach: the file must be BookingStatus.cs"),
        WriteAndDone(NewFile, "public enum BookingStatus { Draft }\n"));

    private static List<(string Kind, string Tier, string Decider)> Routing(TeamHarness h) =>
        h.Rows(LedgerKinds.Configurator).Select(e => (e.Outcome!, e.Model!, JsonDocument.Parse(e.Payload!).RootElement.GetProperty("decider").GetString()!)).ToList();

    [Fact]
    public async Task Verify_fails_twice_then_one_plan_then_act_and_the_third_verify_passes_within_the_default_budgets()
    {
        var model = VerifyFailsTwiceThenPlanThenPass();
        using var h = await TeamHarness.CreateAsync(model, new Limits(8, 3));

        var result = await new TeamRunner(h.Services, h.Handover, TeamHarness.RunId).RunAsync(TeamHarness.TeamOf(T001()), NoAnswers, default);

        Assert.Equal(TeamStatus.Passed, result.Status);
        Assert.Equal(0, model.Remaining);
        Assert.Equal(3, h.Rows(LedgerKinds.Verify).Count(e => e.Stage == "verify"));
        Assert.Equal(["Plan", "Act", "Act", "Act", "Plan", "Act"], h.Rows(LedgerKinds.Configurator).Select(e => e.Outcome));
        Assert.Equal("Frontier", h.Rows(LedgerKinds.Configurator).Last().Model);
    }

    [Fact]
    public async Task A_router_that_keeps_asking_to_plan_is_held_to_one_plan_per_failed_verify_and_the_ledger_says_why()
    {
        using var h = await TeamHarness.CreateAsync(new ScriptedChatClient(), new Limits(8, 3));
        // The router acts on routine turns and asks to plan on every turn after the second failed verify.
        var script = Script(
            Call("declare_done", new { summary = "verify block already fails" }), Say("done"),
            WriteAndDone(Other, "// 1\n"),
            WriteAndDone(Other, "// 2\n"),
            Say("Approach: the file must be BookingStatus.cs"),
            WriteAndDone(NewFile, "public enum BookingStatus { Draft }\n"));
        var svc = Restarted(h, script, new Limits(8, 3), new AlwaysReplan());

        var result = await new TeamRunner(svc, h.Handover, TeamHarness.RunId).RunAsync(TeamHarness.TeamOf(T001()), NoAnswers, default);

        Assert.Equal(TeamStatus.Passed, result.Status);
        Assert.Equal(0, script.Remaining);
        var rows = h.Rows(LedgerKinds.Configurator).ToList();
        Assert.Equal(["Act", "Act", "Act", "Plan", "Act"], rows.Select(e => e.Outcome));
        var override_ = JsonDocument.Parse(rows[^1].Payload!).RootElement;
        Assert.Equal("harness", override_.GetProperty("decider").GetString());
        Assert.Contains("already planned since the last verify", override_.GetProperty("reason").GetString());
        Assert.Equal("Frontier", rows[^1].Model);
    }

    [Fact]
    public void The_heuristic_plans_once_after_repeated_failed_verifies_then_acts_on_a_frontier_model()
    {
        var h = new HeuristicConfigurator();
        var first = h.DecideAsync(new TurnContext("T", 5, 2, true, true, 0)).AsTask().Result;
        var then = h.DecideAsync(new TurnContext("T", 6, 2, true, true, 0, PlannedSinceVerify: true)).AsTask().Result;
        Assert.Equal(TurnKind.Plan, first.Kind);
        Assert.Equal((TurnKind.Act, ModelTier.Frontier), (then.Kind, then.Tier));
    }

    [Fact]
    public void The_router_never_sees_the_in_process_field()
    {
        var json = JsonSerializer.Serialize(new TurnContext("T", 1, 2, true, true, 0, true), new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.DoesNotContain("plannedSinceVerify", json, StringComparison.OrdinalIgnoreCase);
    }

    // ---- the fact is rebuilt from the ledger ----

    private static LedgerEvent Ev(TaskEvent e) => new(TeamHarness.RunId, "S2", "task", LedgerKinds.TaskEvent, TaskId: "T-001", Payload: Core.EncodeEvent(e));
    private static LedgerEvent Plan(bool note = true) => new(TeamHarness.RunId, "S2", "task_plan", LedgerKinds.Turn, TaskId: "T-001",
        Payload: note ? """{"note":"n","context":[],"rejected":[]}""" : """{"needs_decision":"q"}""");
    private static VerifyOutcome Out(int code) => new("tests", code, 1L, "");
    private static readonly TaskEvent Failed = TaskEvent.NewVerifyCompleted(ListModule.OfSeq([Out(1)]), FSharpList<VerifyOutcome>.Empty);

    [Fact]
    public void A_plan_turn_counts_until_the_next_verify()
    {
        Assert.False(ReplanHistory.PlannedSinceVerify([]));
        Assert.True(ReplanHistory.PlannedSinceVerify([Ev(TaskEvent.NewTurnStarted(ModelTier.Frontier)), Plan(), Ev(TaskEvent.TurnEnded)]));
        Assert.False(ReplanHistory.PlannedSinceVerify([Plan(), Ev(Failed)]));
        Assert.True(ReplanHistory.PlannedSinceVerify([Plan(), Ev(Failed), Plan()]));
    }

    [Fact]
    public void A_plan_turn_that_only_raised_a_question_or_was_killed_before_its_row_does_not_count()
    {
        Assert.False(ReplanHistory.PlannedSinceVerify([Ev(TaskEvent.NewTurnStarted(ModelTier.Frontier)), Plan(note: false)]));
        Assert.False(ReplanHistory.PlannedSinceVerify([Ev(TaskEvent.NewTurnStarted(ModelTier.Frontier))])); // killed mid-turn: no row
    }

    [Fact]
    public void An_answered_decision_does_not_hide_or_invent_a_plan()
    {
        var nd = new NeedsDecision("q", FSharpList<ElementId>.Empty, "agent", FSharpList<DecisionOption>.Empty, Microsoft.FSharp.Core.FSharpOption<string>.None);
        Assert.True(ReplanHistory.PlannedSinceVerify([Plan(), Ev(TaskEvent.NewNeedsDecisionRaised(nd)), Ev(TaskEvent.NewDecisionBound(DecisionId.NewDecisionId("D-1")))]));
        Assert.False(ReplanHistory.PlannedSinceVerify([Ev(Failed), Ev(TaskEvent.NewNeedsDecisionRaised(nd)), Ev(TaskEvent.NewDecisionBound(DecisionId.NewDecisionId("D-1")))]));
    }

    [Fact]
    public void A_review_a_return_to_the_test_author_and_a_reopen_each_start_the_count_again()
    {
        var review = TaskEvent.NewReviewCompleted(new ReviewResult(FSharpList<Finding>.Empty, FSharpList<Finding>.Empty, Independence.Independent, false));
        foreach (var e in new[] { review, TaskEvent.NewReturnedToTestAuthor("p"), TaskEvent.NewReopened("f"), TaskEvent.NewReviewGuided("g") })
            Assert.False(ReplanHistory.PlannedSinceVerify([Plan(), Ev(e)]));
    }

    [Fact]
    public void Rows_of_another_task_are_left_to_the_caller_to_filter()
    {
        // The loop reads only its own task's rows; the fold itself trusts what it is given.
        Assert.True(ReplanHistory.PlannedSinceVerify([Plan()]));
    }

    // ---- item 3: a task that ran out of turns continues when the same run is resumed with a higher limit ----

    private static LedgerEvent TurnRow(string note) => new(TeamHarness.RunId, "S2", "task_plan", LedgerKinds.Turn, TaskId: "T-001", TeamId: "team-T-001", Model: "Frontier",
        Payload: JsonSerializer.Serialize(new { note, context = Array.Empty<object>(), rejected = Array.Empty<object>() }));

    [Fact]
    public async Task A_task_that_ended_with_the_turn_budget_used_up_continues_with_its_uncommitted_work_when_resumed_with_a_higher_limit()
    {
        var run = new CancellationTokenSource();
        var first = Script(
            Say("Approach: add BookingStatus.cs"),
            Call("raise_needs_decision", new { question = "Which statuses?", options = new[] { new { id = "A", summary = "Draft", consequence = "one" }, new { id = "B", summary = "More", consequence = "two" } }, recommended = "A" }), Say("asked"),
            Call("declare_done", new { summary = "tests" }), Say("done"),
            WriteAndDone(Other, "// 1\n"),
            WriteAndDone(Other, "// 2\n"),
            Kill(run)); // the plan turn after the second failed verify
        using var h = await TeamHarness.CreateAsync(first, new Limits(8, 3));
        var team = TeamHarness.TeamOf(T001());

        // Blocked, then answered, then killed in the plan turn: the real ledger's first half.
        var blocked = await new TeamRunner(h.Services, h.Handover, TeamHarness.RunId).RunAsync(team, NoAnswers, default);
        Assert.Equal(TeamStatus.Blocked, blocked.Status);
        var answers = new Dictionary<string, DecisionAnswer> { ["T-001"] = new("T-001", "D-0002", "Draft only") };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new TeamRunner(h.Services, h.Handover, TeamHarness.RunId).RunAsync(team, answers, run.Token));

        // The second half, as the old heuristic wrote it: plan turn after plan turn until the budget ended the task.
        async Task Append(TaskEvent e) => await h.Ledger.AppendAsync(Ev(e) with { TeamId = "team-T-001" });
        await Append(TaskEvent.TurnEnded);
        for (var i = 0; i < 2; i++)
        {
            await Append(TaskEvent.NewTurnStarted(ModelTier.Frontier));
            await h.Ledger.AppendAsync(TurnRow("no change needed; declare_done is not among my tools"));
            await Append(TaskEvent.TurnEnded);
        }
        await Append(TaskEvent.NewTurnStarted(ModelTier.Frontier)); // the ninth turn: over the budget of 8

        var idle = new ScriptedChatClient();
        var stuck = await new TeamRunner(Restarted(h, idle, new Limits(8, 3), new HeuristicConfigurator()), h.Handover, TeamHarness.RunId).RunAsync(team, answers, default);
        Assert.Equal(TeamStatus.Failed, stuck.Status);
        Assert.Contains("TurnBudgetExhausted 8", stuck.Failure);

        var worktree = await h.Services.Git.EnsureTeamAsync(TeamHarness.RunId, "team-T-001", default);
        Assert.True(File.Exists(Path.Combine(worktree, Other)), "the failed attempts' file is in the worktree before the resume");

        // The same run id with FACTORY_MAX_TURNS=12: the next turn acts (the plan is already done), the third verify passes.
        var second = new ScriptedChatClient(WriteAndDone(NewFile, "public enum BookingStatus { Draft }\n"));
        var resumed = await new TeamRunner(Restarted(h, second, new Limits(12, 3), new HeuristicConfigurator()), h.Handover, TeamHarness.RunId).RunAsync(team, answers, default);

        Assert.Equal(TeamStatus.Passed, resumed.Status);
        Assert.Equal(0, second.Remaining);
        var integration = h.Services.Git.IntegrationPath(TeamHarness.RunId);
        Assert.True(File.Exists(Path.Combine(integration, NewFile)));
        Assert.True(File.Exists(Path.Combine(integration, Other)), "the earlier uncommitted work was kept, not reset");
        Assert.Equal("Act", h.Rows(LedgerKinds.Configurator).Last().Outcome);
    }

    // ---- the same for verify attempts, and the advice both ends give ----

    [Fact]
    public async Task A_task_that_ended_with_its_verify_attempts_used_up_continues_when_resumed_with_more_attempts()
    {
        var first = Script(
            Say("Approach: add BookingStatus.cs"), Call("declare_done", new { summary = "tests" }), Say("done"),
            WriteAndDone(Other, "// 1\n"), WriteAndDone(Other, "// 2\n"));
        using var h = await TeamHarness.CreateAsync(first, new Limits(8, 2));
        var team = TeamHarness.TeamOf(T001());

        var stuck = await new TeamRunner(h.Services, h.Handover, TeamHarness.RunId).RunAsync(team, NoAnswers, default);
        Assert.Equal(TeamStatus.Failed, stuck.Status);
        Assert.Contains("VerifyBudgetExhausted", stuck.Failure);

        var second = Script(Say("Approach: write the missing file"), WriteAndDone(NewFile, "public enum BookingStatus { Draft }\n"));
        var resumed = await new TeamRunner(Restarted(h, second, new Limits(8, 3), new HeuristicConfigurator()), h.Handover, TeamHarness.RunId).RunAsync(team, NoAnswers, default);

        Assert.Equal(TeamStatus.Passed, resumed.Status);
        Assert.Equal(0, second.Remaining);
    }

    [Theory]
    [InlineData("T-004: TurnBudgetExhausted 8", "FACTORY_MAX_TURNS")]
    [InlineData("T-004: VerifyBudgetExhausted [{...}]", "FACTORY_MAX_VERIFY_ATTEMPTS")]
    public void The_checkpoint_and_explain_give_the_same_advice_when_a_budget_ran_out(string failure, string setting)
    {
        var message = Checkpoint.UnitMessage("r1", "tags-flow", "ORD-1", "team-" + failure);

        Assert.Contains(setting, message);
        Assert.Contains("--run-id r1", message);
        Assert.DoesNotContain("fix the design on change/tags-flow, re-send", message);

        var rows = new List<LedgerEvent>
        {
            new("r1", "S2", "start", LedgerKinds.RunStarted),
            new("r1", "S2", "task", LedgerKinds.TaskEvent, TaskId: "T-004", Outcome: "Failed", Payload: """{"type":"turn_started","tier":"frontier"}"""),
            new("r1", "S2", "finalize", LedgerKinds.Run, Outcome: "checkpoint", Payload: JsonSerializer.Serialize(new { RunId = "r1", Status = "checkpoint", Detail = message })),
        };
        var explained = Factory.Harness.RunExplainer.Explain(rows);
        Assert.Equal(failure.Contains("Turn") ? "turn_budget" : "verify_budget", explained.Cause);
        Assert.Equal(Factory.Harness.BudgetAdvice.Kind(failure)! , failure.Contains("Turn") ? "turns" : "verify");
        Assert.Contains(setting, Assert.Single(explained.Next));
    }
}
