using Factory.Core;
using Factory.Harness;
using Microsoft.Extensions.AI;
using Factory.S2;
using Factory.Integration.Tests.Support;
using Factory.S2.Teams;
using Xunit;
using static Factory.Integration.Tests.Support.ScriptedChatClient;

namespace Factory.Integration.Tests.Teams;

using Core = Factory.Core.Core;

/// A task with no testWrites has frozen tests. A review that finds the tests weak cannot send it to a test author, and a
/// task that already passed verify is not thrown away on a reviewer's opinion: it parks for a person, and a killed run resumes.
public class FrozenReviewTests
{
    private static readonly IReadOnlyDictionary<string, DecisionAnswer> NoAnswers = new Dictionary<string, DecisionAnswer>();
    private const string NewFile = "src/Fares.Data/BookingStatus.cs";

    private static PlannedTask Frozen(params VerifyEntry[] verify)
    {
        var t = Plans.Task("T-001", verify.Length > 0 ? verify : [Plans.Auto("file exists", $"test -f {NewFile}")]);
        return new PlannedTask(t.Id, t.Title, t.Instructions, t.Elements, t.Writes, Core.ToList<PathPattern>([]), t.DependsOn, t.Covers, t.Verify, t.Unit);
    }

    private static Finding Weak => new(FindingCategory.WeakTests, NewFile, 1, "the test only checks the file exists");
    private static Finding Wrong => new(FindingCategory.Intent, NewFile, 1, "the enum must have a Bound member");

    private static ChatResponse[] FirstTurn(string content = "public enum BookingStatus { Draft }\n") =>
        [Say("Approach: add BookingStatus.cs"), Call("write_file", new { path = NewFile, content }), Call("declare_done", new { summary = "added" }), Say("done")];

    private static ChatResponse[] FixTurn() =>
        [Call("write_file", new { path = NewFile, content = "public enum BookingStatus { Draft, Bound }\n" }), Call("declare_done", new { summary = "fixed" }), Say("done")];

    private static Task<TeamResult> RunAsync(TeamHarness h, PlannedTask task, IReadOnlyDictionary<string, DecisionAnswer>? answers = null, CancellationToken ct = default) =>
        new TeamRunner(h.Services, h.Handover, TeamHarness.RunId).RunAsync(TeamHarness.TeamOf(task), answers ?? NoAnswers, ct);

    [Fact]
    public async Task Weak_tests_with_other_findings_send_the_other_findings_to_the_implementer_and_keep_the_weak_one_visible()
    {
        var model = new ScriptedChatClient([.. FirstTurn(), .. FixTurn()]);
        using var h = await TeamHarness.CreateAsync(model, new Limits(8, 3));
        h.Reviewer.Then(Weak, Wrong);

        var result = await RunAsync(h, Frozen());

        Assert.Equal(TeamStatus.Passed, result.Status);
        Assert.Equal(2, h.Reviewer.Requests.Count);
        Assert.Equal(0, model.Remaining);
        var fixBrief = string.Join("\n", model.Requests.Last().Select(m => m.Text));
        Assert.Contains("the enum must have a Bound member", fixBrief);
        Assert.Contains("the test only checks the file exists", fixBrief); // visible, not lost
        Assert.Contains("frozen", fixBrief);
        Assert.DoesNotContain(h.Rows(LedgerKinds.Turn), t => t.Payload!.Contains("\"role\":\"test-author\""));
        Assert.DoesNotContain(h.Rows(LedgerKinds.TaskEvent), e => e.Outcome == "Abandon");
    }

    [Fact]
    public async Task Only_weak_tests_park_the_task_for_a_person_and_a_resume_from_the_parked_state_asks_again()
    {
        var model = new ScriptedChatClient(FirstTurn());
        using var h = await TeamHarness.CreateAsync(model, new Limits(8, 3));
        h.Reviewer.Then(Weak);

        var first = await RunAsync(h, Frozen());

        Assert.Equal(TeamStatus.Blocked, first.Status);
        Assert.Equal("reviewer", first.Blocked!.Source);
        Assert.Contains("frozen", first.Blocked.Question);
        Assert.Contains("the test only checks the file exists", first.Blocked.Question);
        Assert.Equal(["A", "B", "C"], first.Blocked.Options.Select(o => o.Id).ToArray());
        Assert.DoesNotContain(h.Rows(LedgerKinds.TaskEvent), e => e.Outcome == "Abandon");
        Assert.DoesNotContain(h.Rows(LedgerKinds.Turn), t => t.Payload!.Contains("\"role\":\"test-author\""));

        // a fresh runner (a restart) finds it parked: the same question, no new review, no new turn
        var again = await RunAsync(h, Frozen());
        Assert.Equal(TeamStatus.Blocked, again.Status);
        Assert.Equal(first.Blocked.Question, again.Blocked!.Question);
        Assert.Single(h.Reviewer.Requests);
    }

    [Fact]
    public async Task A_designer_can_accept_a_task_parked_for_weak_frozen_tests_with_a_note()
    {
        var model = new ScriptedChatClient(FirstTurn());
        using var h = await TeamHarness.CreateAsync(model, new Limits(8, 3));
        h.Reviewer.Then(Weak);
        await RunAsync(h, Frozen());

        var answers = new Dictionary<string, DecisionAnswer> { ["T-001"] = new("T-001", null, "the tests are generated, fix them in the design", "A") };
        var result = await RunAsync(h, Frozen(), answers);

        Assert.Equal(TeamStatus.Passed, result.Status);
        Assert.Contains(h.Rows(LedgerKinds.Review), e => e.Outcome == "accepted" && e.Payload!.Contains("fix them in the design") && e.Payload.Contains("WeakTests"));
    }

    [Fact]
    public async Task Guidance_for_a_task_parked_for_weak_frozen_tests_goes_to_the_implementer()
    {
        var model = new ScriptedChatClient([.. FirstTurn(), .. FixTurn()]);
        using var h = await TeamHarness.CreateAsync(model, new Limits(8, 3));
        h.Reviewer.Then(Weak);
        await RunAsync(h, Frozen());

        var answers = new Dictionary<string, DecisionAnswer> { ["T-001"] = new("T-001", null, "also add a Bound member", "C") };
        var result = await RunAsync(h, Frozen(), answers);

        Assert.Equal(TeamStatus.Passed, result.Status);
        Assert.Contains(model.Requests.Last().Select(m => m.Text), t => t.Contains("also add a Bound member"));
        Assert.DoesNotContain(h.Rows(LedgerKinds.Turn), t => t.Payload!.Contains("\"role\":\"test-author\""));
    }

    // ---- resume ----

    private static async Task<(TeamResult Second, TeamHarness H, ScriptedChatClient Model)> KilledAtAsync(Func<LedgerEvent, bool> crashPoint, ChatResponse[] script)
    {
        var model = new ScriptedChatClient(script);
        var h = await TeamHarness.CreateAsync(model, new Limits(8, 3));
        var crashed = false;
        h.Ledger.OnAppend = e => { if (!crashed && crashPoint(e)) { crashed = true; throw new OperationCanceledException(); } };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => RunAsync(h, Frozen()));
        Assert.True(crashed);
        h.Ledger.OnAppend = null;
        var second = await RunAsync(h, Frozen()); // a restart: same run id, the ledger decides where it is
        return (second, h, model);
    }

    [Fact]
    public async Task A_frozen_task_killed_after_the_skip_row_and_before_the_red_run_finished_resumes_and_passes()
    {
        var (second, h, model) = await KilledAtAsync(e => e.Kind == LedgerKinds.Configurator && e.Outcome == "SkipTestAuthor", FirstTurn());
        using var _ = h;

        Assert.Equal(TeamStatus.Passed, second.Status);
        Assert.Equal(0, model.Remaining);
        Assert.DoesNotContain(h.Rows(LedgerKinds.TaskEvent), e => e.Outcome == "Abandon");
        Assert.Single(h.Rows(LedgerKinds.Verify), e => e.Stage == "verify");
    }

    [Fact]
    public async Task A_frozen_task_killed_after_the_tests_were_authored_resumes_in_the_implementer_and_passes()
    {
        var (second, h, model) = await KilledAtAsync(e => e.Kind == LedgerKinds.TaskEvent && e.Payload!.Contains("tests_authored"), FirstTurn());
        using var _ = h;

        Assert.Equal(TeamStatus.Passed, second.Status);
        Assert.Equal(0, model.Remaining);
        Assert.DoesNotContain(h.Rows(LedgerKinds.TaskEvent), e => e.Outcome == "Abandon");
    }

    [Fact]
    public async Task A_frozen_tasks_red_run_that_timed_out_parks_and_a_decision_runs_it_again_and_goes_on()
    {
        var counter = Path.Combine(Directory.CreateTempSubdirectory("red-").FullName, "n");
        // the first two runs hang (the gate re-runs a timeout once, so that is one timed out red run); later runs behave
        var check = Plans.Auto("file exists",
            $"n=$(cat {counter} 2>/dev/null || echo 0); echo $((n+1)) > {counter}; if [ $n -lt 2 ]; then sleep 5; fi; test -f {NewFile}", timeoutSeconds: 1);
        var model = new ScriptedChatClient(FirstTurn());
        using var h = await TeamHarness.CreateAsync(model, new Limits(8, 3));

        var first = await RunAsync(h, Frozen(check));
        Assert.Equal(TeamStatus.Blocked, first.Status);
        Assert.Equal("environment", first.Blocked!.Source);

        var answers = new Dictionary<string, DecisionAnswer> { ["T-001"] = new("T-001", "D-0001", "machine was busy") };
        var second = await RunAsync(h, Frozen(check), answers);

        Assert.Equal(TeamStatus.Passed, second.Status);
        Assert.Equal(0, model.Remaining);
        Assert.DoesNotContain(h.Rows(LedgerKinds.TaskEvent), e => e.Outcome == "Abandon");
    }
}
