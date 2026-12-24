using System.Text.Json;
using Factory.Core;
using Factory.Harness;
using Factory.Harness.Registry;
using Factory.S2;
using Factory.Integration.Tests.Support;
using Factory.S2.Teams;
using Microsoft.Extensions.AI;
using Xunit;
using static Factory.Integration.Tests.Support.ScriptedChatClient;

namespace Factory.Integration.Tests.Teams;

using Core = Factory.Core.Core;

/// A real run abandoned a page task as "not making progress" after one implementer turn: its tests were frozen
/// (no testWrites), a test-author turn still ran and counted as a turn without change, and the implementer's turn
/// was spent on refused shell commands until the call cap ended it with nothing written.
public class EmptyTurnsTests
{
    private static readonly IReadOnlyDictionary<string, DecisionAnswer> NoAnswers = new Dictionary<string, DecisionAnswer>();
    private const string NewFile = "src/Fares.Data/BookingStatus.cs";
    private const string Existing = "src/Fares.Data/Booking.cs";

    private static PlannedTask Task(bool frozenTests, params VerifyEntry[] verify)
    {
        var t = Plans.Task("T-001", verify.Length > 0 ? verify : [Plans.Auto("file exists", $"test -f {NewFile}")]);
        return frozenTests
            ? new PlannedTask(t.Id, t.Title, t.Instructions, t.Elements, t.Writes, Core.ToList<PathPattern>([]), t.DependsOn, t.Covers, t.Verify, t.Unit)
            : t;
    }

    private static ChatResponse Batch(params (string Tool, object Args)[] calls) =>
        new(new ChatMessage(ChatRole.Assistant, calls.Select(c => (AIContent)new FunctionCallContent(Guid.NewGuid().ToString("N"), c.Tool,
            c.Args.GetType().GetProperties().ToDictionary(p => p.Name, p => p.GetValue(c.Args)))).ToList()))
        { Usage = new UsageDetails { InputTokenCount = 100, OutputTokenCount = 20, TotalTokenCount = 120 } };

    private static (string, object)[] Refused() =>
        new[] { "pwd", "find .", "cat a.txt", "head b.txt", "tree", "stat c", "grep x y", "wc d" }.Select(c => ("run_command", (object)new { command = c })).ToArray();

    private static (string, object)[] Reads(int n) =>
        Enumerable.Range(0, n).Select(_ => ("read_file", (object)new { path = Existing })).ToArray();

    private static string Write => "public enum BookingStatus { Draft }\n";

    private static async Task<(TeamResult Result, TeamHarness H)> RunAsync(ScriptedChatClient model, PlannedTask task, Limits? limits = null)
    {
        var h = await TeamHarness.CreateAsync(model, limits ?? new Limits(8, 3));
        var result = await new TeamRunner(h.Services, h.Handover, TeamHarness.RunId).RunAsync(TeamHarness.TeamOf(task), NoAnswers, default);
        return (result, h);
    }

    /// The real shape: no testWrites; turn one is reads plus refused commands; turn two writes; the task passes.
    [Fact]
    public async Task A_task_with_frozen_tests_passes_after_a_first_turn_of_reads_and_refused_commands()
    {
        var model = new ScriptedChatClient(
            Say("Approach: add BookingStatus.cs"),
            Batch([.. Refused(), .. Reads(7)]),
            Batch(Reads(7)),
            Say("I will write it now"),
            Call("write_file", new { path = NewFile, content = Write }),
            Call("declare_done", new { summary = "added" }), Say("done"));

        var (result, h) = await RunAsync(model, Task(frozenTests: true));
        using var _ = h;

        Assert.Equal(TeamStatus.Passed, result.Status);
        Assert.Equal(0, model.Remaining);
        Assert.DoesNotContain(h.Rows(LedgerKinds.Turn), t => t.Stage == "act" && t.Payload!.Contains("\"role\":\"test-author\""));
        Assert.Contains(h.Rows(LedgerKinds.Configurator), e => e.Outcome == "SkipTestAuthor" && e.Payload!.Contains("testWrites"));
        Assert.Single(h.Rows(LedgerKinds.Verify), e => e.Stage == "red_run");
    }

    [Fact]
    public async Task A_red_run_that_passes_without_the_implementation_stops_a_task_nobody_can_write_tests_for()
    {
        var model = new ScriptedChatClient(); // no model call may happen
        var (result, h) = await RunAsync(model, Task(true, Plans.Auto("always green", "true")));
        using var _ = h;

        Assert.Equal(TeamStatus.Failed, result.Status);
        Assert.Contains("always green", result.Failure);
        Assert.Contains("testWrites", result.Failure);
        Assert.DoesNotContain("not making progress", result.Failure);
        Assert.Empty(h.Rows(LedgerKinds.Turn));
    }

    [Fact]
    public async Task An_implementer_handing_the_tests_back_stops_a_task_with_frozen_tests()
    {
        var model = new ScriptedChatClient(
            Say("Approach: x"),
            Call("return_to_test_author", new { problem = "the fixture is wrong" }), Say("done"));
        var (result, h) = await RunAsync(model, Task(true));
        using var _ = h;

        Assert.Equal(TeamStatus.Failed, result.Status);
        Assert.Contains("the fixture is wrong", result.Failure);
        Assert.DoesNotContain("not making progress", result.Failure);
        Assert.Equal(0, model.Remaining);
    }

    /// The stall count belongs to a phase: the test author changing nothing must not count against the implementer.
    [Fact]
    public async Task A_test_author_turn_with_no_change_does_not_count_against_the_implementer()
    {
        var model = new ScriptedChatClient(
            Say("Approach: x"),
            Call("declare_done", new { summary = "verify block already fails" }), Say("done"),
            Say("thinking, nothing written"),
            Call("write_file", new { path = NewFile, content = Write }),
            Call("declare_done", new { summary = "added" }), Say("done"));
        var (result, h) = await RunAsync(model, Task(frozenTests: false));
        using var _ = h;

        Assert.Equal(TeamStatus.Passed, result.Status);
        Assert.Equal(0, model.Remaining);
    }

    [Fact]
    public async Task The_same_role_with_no_change_for_two_turns_in_a_row_still_abandons()
    {
        var model = new ScriptedChatClient(
            Say("Approach: x"),
            Call("declare_done", new { summary = "verify block already fails" }), Say("done"),
            Say("thinking"), Say("thinking more"));
        var (result, h) = await RunAsync(model, Task(frozenTests: false));
        using var _ = h;

        Assert.Equal(TeamStatus.Failed, result.Status);
        Assert.Contains("not making progress", result.Failure);
    }

    /// A turn ended at the cap with nothing written is not done: no verify, and the next turn is told to write first.
    [Fact]
    public async Task A_turn_capped_with_nothing_written_is_not_verified_and_the_next_turn_is_told_to_write()
    {
        var model = new ScriptedChatClient(
            Say("Approach: x"),
            Batch(Reads(8)), Batch(Reads(7)),
            Call("write_file", new { path = NewFile, content = Write }),
            Call("declare_done", new { summary = "added" }), Say("done"));
        var (result, h) = await RunAsync(model, Task(frozenTests: true));
        using var _ = h;

        Assert.Equal(TeamStatus.Passed, result.Status);
        Assert.Single(h.Rows(LedgerKinds.Verify), e => e.Stage == "verify"); // none on the unchanged code
        var told = model.Requests.Any(r => r.Any(m => m.Text.Contains("ended with nothing written")));
        Assert.True(told);
    }

    /// With work already on the worktree a capped turn still counts as done, as before.
    [Fact]
    public async Task A_turn_capped_with_work_on_the_worktree_is_still_verified()
    {
        var model = new ScriptedChatClient(
            Say("Approach: x"),
            Call("write_file", new { path = NewFile, content = Write }),
            Batch(Reads(7)), Batch(Reads(7)));
        var (result, h) = await RunAsync(model, Task(frozenTests: true));
        using var _ = h;

        Assert.Equal(TeamStatus.Passed, result.Status);
        Assert.Single(h.Rows(LedgerKinds.Verify), e => e.Stage == "verify");
        Assert.Contains(h.Rows(LedgerKinds.Turn), t => JsonDocument.Parse(t.Payload!).RootElement.TryGetProperty("capped", out var c) && c.GetBoolean());
    }
}
