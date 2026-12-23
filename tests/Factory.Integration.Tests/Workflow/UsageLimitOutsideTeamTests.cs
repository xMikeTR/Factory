using System.Text.Json;
using Factory.Core;
using Factory.Harness;
using Factory.Harness.Registry;
using Factory.Integration.Tests.Support;
using Factory.S2;
using Xunit;
using static Factory.Integration.Tests.Support.ScriptedChatClient;
using static Factory.Integration.Tests.Support.TaskAwareModel;

namespace Factory.Integration.Tests.Workflow;

/// A usage limit outside a team (the planner, a reviewer, the merge) ends the run as parked, and the run's ledger says why,
/// once, with the command that goes on: `explain` names the cause instead of "unknown".
public class UsageLimitOutsideTeamTests
{
    private const string Run = TeamHarness.RunId;

    private sealed class Human : IHumanChannel
    {
        public Task<MergeApprovalResponse> ApproveAsync(MergeApprovalRequest request, CancellationToken ct) => Task.FromResult(new MergeApprovalResponse(request.RunId, true, "t"));
    }

    /// The run as the CLI does it: the workflow inside RecordAsync, the end row written by `ended`, the limit row by `stopped`.
    private static Task<int> RunLikeTheCli(TeamHarness h, string runDir, string handover) =>
        RunOutcomeFile.RecordAsync(runDir, Run, async () =>
            {
                var result = await WorkflowHost.RunAsync(S2Workflow.Build(h.Services),
                    new StartRun(Run, handover, ResumeArgs: ["run", "--handover", "h.json", "--run-id", Run]), new Human(), default);
                return new RunOutcome(result!.Status, result.Detail, RunOutcome.ExitCodeOf(result.Status));
            },
            o => RunAttempt.EndAsync(h.Services.Ledger, Run, o.Status, o.Reason, CancellationToken.None),
            resets => UsageLimitStop.LogAsync(h.Services.Ledger, Run, resets, CancellationToken.None));

    private static async Task<List<LedgerEvent>> RowsAsync(TeamHarness h)
    {
        var rows = new List<LedgerEvent>();
        await foreach (var r in h.Services.Ledger.ReadAsync(Run)) rows.Add(r);
        return rows;
    }

    [Fact]
    public async Task A_limit_at_the_planner_parks_the_run_writes_one_usage_limit_row_and_explain_names_the_cause_and_the_resume_command()
    {
        var model = new TaskAwareModel().Planner(Limit);
        using var h = await TeamHarness.CreateAsync(model, new Limits(8, 3));
        var runDir = Path.Combine(h.StateDir, "runs", Run);

        var code = await RunLikeTheCli(h, runDir, h.WriteHandoverJson());

        Assert.Equal(3, code);
        using var result = JsonDocument.Parse(File.ReadAllText(Path.Combine(runDir, "result.json")));
        Assert.Equal("parked", result.RootElement.GetProperty("status").GetString());
        var row = Assert.Single(h.Rows(LedgerKinds.UsageLimit));
        Assert.Equal("stopped", row.Outcome);
        Assert.Empty(h.Rows(LedgerKinds.UnitGate));
        Assert.DoesNotContain(h.Rows(LedgerKinds.TaskEvent), r => r.Outcome == "Failed");

        var why = RunExplainer.Explain(await RowsAsync(h));
        Assert.Equal("usage_limit", why.Cause);
        Assert.Contains(ResetsText, why.Summary);
        Assert.Contains($"factory-s2 run --handover h.json --run-id {Run}", why.Next.Single());
        Assert.Contains($"factory-s2 run --handover h.json --run-id {Run}", result.RootElement.GetProperty("reason").GetString());
    }

    [Fact]
    public async Task A_stop_the_wave_already_recorded_is_not_recorded_a_second_time_by_the_exit_path()
    {
        using var h = await TeamHarness.CreateAsync(new ScriptedChatClient(), new Limits(8, 3));
        await h.Services.LogAsync(Run, "run", LedgerKinds.RunStarted, payload: "{}");

        var first = await UsageLimitStop.LogAsync(h.Services.Ledger, Run, ResetsText, default);
        var again = await UsageLimitStop.LogAsync(h.Services.Ledger, Run, ResetsText, default);

        Assert.Equal(first, again);
        Assert.Single(h.Rows(LedgerKinds.UsageLimit));

        // a new attempt that stops again is a new stop
        await h.Services.LogAsync(Run, "run", LedgerKinds.RunStarted, payload: "{}");
        await UsageLimitStop.LogAsync(h.Services.Ledger, Run, ResetsText, default);
        Assert.Equal(2, h.Rows(LedgerKinds.UsageLimit).Count());
    }
}
