using Factory.Core;
using Factory.Harness;
using Factory.Harness.Policy;
using Factory.Integration.Tests.Support;
using Factory.S2;
using Factory.S2.Teams;
using Microsoft.Extensions.AI;
using Xunit;
using static Factory.Integration.Tests.Support.ScriptedChatClient;

namespace Factory.Integration.Tests.Teams;

/// A live run's implementer wrote one file and then called check_quality 49 times, with no edit in between, until it was stopped by hand:
/// the tool is exempt from the tool-call cap, so nothing bounded it.
public class CheckLoopTests
{
    private static readonly IReadOnlyDictionary<string, DecisionAnswer> NoAnswers = new Dictionary<string, DecisionAnswer>();
    private const string NewFile = "src/Fares.Data/BookingStatus.cs";
    private static readonly QualityPolicy UiOn = new(QualityMode.Off, new QualityThresholds(15, 30.0, 80), Ui: new UiPolicy([], []));

    private static async Task<(TeamResult Result, TeamHarness H)> RunAsync(ScriptedChatClient model)
    {
        var h = await TeamHarness.CreateAsync(model, new Limits(8, 3), qualityPolicy: UiOn);
        var task = Plans.Task("T-001", Plans.Auto("file exists", $"test -f {NewFile}"));
        return (await new TeamRunner(h.Services, h.Handover, TeamHarness.RunId).RunAsync(TeamHarness.TeamOf(task), NoAnswers, default), h);
    }

    private static IEnumerable<ChatResponse> Checks(int n) => Enumerable.Range(0, n).Select(_ => Call("check_quality", new { }));

    private static ChatResponse[] Head() =>
    [
        Say("Approach: add BookingStatus.cs"), Call("declare_done", new { summary = "tests first" }), Say("done"),
        Call("write_file", new { path = NewFile, content = "public enum BookingStatus { Draft }\n" }),
    ];

    private static IEnumerable<string> Answers(ScriptedChatClient model) =>
        model.Requests.SelectMany(r => r).SelectMany(m => m.Contents).OfType<FunctionResultContent>().Select(r => r.Result?.ToString() ?? "").Distinct();

    [Fact]
    public async Task A_model_that_calls_check_quality_forever_on_unchanged_code_ends_its_turn_and_goes_on_to_verify()
    {
        var model = new ScriptedChatClient([.. Head(), .. Checks(200)]);
        var (result, h) = await RunAsync(model);
        using var _ = h;

        Assert.Equal(TeamStatus.Passed, result.Status); // verify judged the worktree, as for a capped turn
        Assert.True(model.Remaining > 150, $"the model was asked {200 - model.Remaining} more times than it should have been");
        var turn = Assert.Single(h.Rows(LedgerKinds.Turn), t => t.Payload!.Contains("repeat_capped") && !t.Payload.Contains("s2-test-author"));
        Assert.Contains("\"repeat_capped\":true", turn.Payload);
        Assert.Contains("\"capped\":false", turn.Payload); // its own outcome, not the tool-call cap
        Assert.Contains(h.Rows(LedgerKinds.ToolCall), e => e.Outcome == "repeat_capped");
    }

    [Fact]
    public async Task A_repeat_on_unchanged_code_is_answered_from_the_last_check_with_the_way_out()
    {
        var model = new ScriptedChatClient([.. Head(), .. Checks(2), Call("declare_done", new { summary = "added" }), Say("done")]);
        var (result, h) = await RunAsync(model);
        using var _ = h;

        Assert.Equal(TeamStatus.Passed, result.Status);
        var repeat = Assert.Single(Answers(model), a => a.Contains("not run again"));
        Assert.Contains("declare_done", repeat);
        var turn = Assert.Single(h.Rows(LedgerKinds.Turn), t => t.Payload!.Contains("repeat_capped") && !t.Payload.Contains("s2-test-author"));
        Assert.Contains("\"repeat_capped\":false", turn.Payload);
    }

    [Fact]
    public async Task What_check_quality_answered_is_in_the_ledger_bounded()
    {
        var model = new ScriptedChatClient([.. Head(), .. Checks(1), Call("declare_done", new { summary = "added" }), Say("done")]);
        var (_, h) = await RunAsync(model);
        using var _h = h;

        var row = Assert.Single(h.Rows(LedgerKinds.ToolCall), e => e.Payload!.Contains("\"tool\":\"check_quality\""));
        Assert.Contains("\"answer\":\"no quality findings\"", row.Payload);
    }
}
