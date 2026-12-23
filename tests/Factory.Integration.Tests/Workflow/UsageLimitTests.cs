using System.Text.Json;
using Factory.Core;
using Factory.Harness;
using Factory.Integration.Tests.Support;
using Factory.S2;
using Microsoft.Extensions.AI;
using Xunit;
using static Factory.Integration.Tests.Support.ScriptedChatClient;

namespace Factory.Integration.Tests.Workflow;

/// The model account's usage limit ends a run cleanly: no task or gate is blamed, nothing is lost, and the report says how to go on.
public class UsageLimitTests
{
    private const string Limit = """{"type":"result","subtype":"success","is_error":true,"result":"You've hit your 5-hour limit · resets 6:30pm (Europe/Lisbon)","session_id":"s"}""";

    private static Task<ChatResponse> Ask(string stdout) =>
        new ClaudeCodeChatClient("m", run: (_, _, _) => Task.FromResult(stdout)).GetResponseAsync([new(ChatRole.User, "x")]);

    [Fact]
    public async Task The_cli_saying_the_usage_limit_is_reached_is_a_usage_limit_with_its_reset_time()
    {
        var e = await Assert.ThrowsAsync<ModelUsageLimitException>(() => Ask(Limit));
        Assert.Equal("resets 6:30pm (Europe/Lisbon)", e.Resets);
        Assert.StartsWith("claude reported an error: You've hit your 5-hour limit", e.Message);
    }

    [Theory]
    [InlineData("You've hit your weekly limit", null)]
    [InlineData("You've hit your 5-hour limit", null)]
    [InlineData("Claude usage limit reached. Your limit will reset at 3pm", "resets at 3pm")]
    public async Task Other_wordings_of_the_same_sentence_match_with_or_without_a_reset_time(string text, string? resets)
    {
        var e = await Assert.ThrowsAsync<ModelUsageLimitException>(() => Ask(JsonSerializer.Serialize(new { is_error = true, result = text })));
        Assert.Equal(resets, e.Resets);
    }

    [Theory]
    [InlineData("unknown model")]
    [InlineData("the upload exceeded the file size limit")]
    [InlineData("Invalid request: max_tokens is over the model's limit")]
    [InlineData("Tool failed: you've hit your own limit of retries")]
    [InlineData("API Error: 429 rate limited, retry later")]
    public async Task An_ordinary_failure_that_mentions_a_limit_stays_an_ordinary_failure(string text)
    {
        var e = await Assert.ThrowsAsync<InvalidOperationException>(() => Ask(JsonSerializer.Serialize(new { is_error = true, result = text })));
        Assert.IsNotType<ModelUsageLimitException>(e);
        Assert.Contains(text, e.Message);
    }

    [Fact]
    public void The_limit_is_found_inside_wrappers_and_aggregates()
    {
        var inner = new ModelUsageLimitException("x", "resets 9pm");
        Assert.Same(inner, ModelUsageLimitException.In(new AggregateException(new InvalidOperationException("a"), new InvalidOperationException("b", inner))));
        Assert.Null(ModelUsageLimitException.In(new InvalidOperationException("limit")));
    }

    /// Says the usage limit on its third call: after the planner's two, at the first task's planning.
    private sealed class LimitedAfterPlanner(ScriptedChatClient inner) : IChatClient
    {
        private int _calls;
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            Interlocked.Increment(ref _calls) > 2 ? throw new ModelUsageLimitException("claude reported an error: You've hit your 5-hour limit · resets 6:30pm (Europe/Lisbon)", "resets 6:30pm (Europe/Lisbon)")
                : inner.GetResponseAsync(messages, options, cancellationToken);
        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            inner.GetStreamingResponseAsync(messages, options, cancellationToken);
        public object? GetService(Type serviceType, object? serviceKey = null) => inner.GetService(serviceType, serviceKey);
        public void Dispose() => inner.Dispose();
    }

    private sealed class NoHuman : IHumanChannel
    {
        public Task<MergeApprovalResponse> ApproveAsync(MergeApprovalRequest request, CancellationToken ct) => Task.FromResult(new MergeApprovalResponse(request.RunId, true, "t"));
    }

    [Fact]
    public async Task A_run_that_hits_the_limit_in_a_wave_parks_without_a_failed_task_a_unit_gate_or_a_checkpoint_and_explains_itself()
    {
        var model = new ScriptedChatClient();
        using var h = await TeamHarness.CreateAsync(new LimitedAfterPlanner(model), new Limits(8, 3));
        model.Enqueue(SubmitPlan(S2WorkflowTests.PlanFor(h.Handover)), Say("submitted"));

        var result = await WorkflowHost.RunAsync(S2Workflow.Build(h.Services),
            new StartRun(TeamHarness.RunId, h.WriteHandoverJson(), ResumeArgs: ["run", "--handover", "h.json", "--run-id", TeamHarness.RunId]), new NoHuman(), default);

        Assert.Equal("parked", result!.Status);
        Assert.Equal(3, RunOutcome.ExitCodeOf(result.Status));
        Assert.Contains("usage limit was reached (resets 6:30pm (Europe/Lisbon))", result.Detail);
        Assert.Contains("nothing is lost", result.Detail);
        Assert.Contains($"factory-s2 run --handover h.json --run-id {TeamHarness.RunId}", result.Detail);
        Assert.DoesNotContain("fix the design", result.Detail);
        Assert.Empty(h.Rows(LedgerKinds.UnitGate));
        Assert.Empty(h.Rows(LedgerKinds.Checkpoint));
        Assert.DoesNotContain(h.Rows(LedgerKinds.TaskEvent), r => r.Outcome == "Failed");
        Assert.Equal("stopped", Assert.Single(h.Rows(LedgerKinds.UsageLimit)).Outcome);

        var rows = new List<LedgerEvent>();
        await foreach (var r in h.Services.Ledger.ReadAsync(TeamHarness.RunId)) rows.Add(r);
        var why = RunExplainer.Explain(rows);
        Assert.Equal("usage_limit", why.Cause);
        Assert.Contains("resets 6:30pm (Europe/Lisbon)", why.Summary);
        Assert.Contains($"factory-s2 run --handover h.json --run-id {TeamHarness.RunId}", why.Next.Single());
    }
}
