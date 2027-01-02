using Xunit;
using System.Text.Json;
using Factory.Core;
using Factory.Harness;
using Factory.Integration.Tests.Support;
using Microsoft.Extensions.AI;
using static Factory.Integration.Tests.Support.ScriptedChatClient;

namespace Factory.Integration.Tests.Agents;

public class FactoryAgentsTests
{
    private readonly MemoryLedger _ledger = new();
    private bool _wrote;

    private IList<AITool> Tools() =>
    [
        AIFunctionFactory.Create((string path) => { _wrote = true; return $"wrote {path}"; }, "write_file"),
        AIFunctionFactory.Create((string path) => $"contents of {path}", "read_file"),
    ];

    private static readonly AgentScope Scope = new("run-1", Roles.TaskPlanner, "team-T-001", "T-001");

    [Fact]
    public async Task Denied_tool_is_not_invoked_and_is_ledgered()
    {
        var model = new ScriptedChatClient(Call("write_file", new { path = "src/x.cs" }), Say("ok"));
        var agent = new FactoryAgents(_ => model, new RoleAllowListPolicy(), _ledger).Create(Scope, ModelTier.Standard, "plan", Tools());

        await agent.RunAsync("go");

        Assert.False(_wrote);
        var row = Assert.Single(_ledger.Events, e => e.Kind == LedgerKinds.ToolCall);
        Assert.Equal("denied", row.Outcome);
        Assert.Equal(("run-1", "team-T-001", "T-001"), (row.RunId, row.TeamId, row.TaskId));
        using var payload = JsonDocument.Parse(row.Payload!);
        Assert.Equal("write_file", payload.RootElement.GetProperty("tool").GetString());
        Assert.Contains("may not call", payload.RootElement.GetProperty("reason").GetString());

        var result = model.Requests[1].SelectMany(m => m.Contents).OfType<FunctionResultContent>().Single();
        Assert.StartsWith("DENIED by policy", result.Result?.ToString());
    }

    [Fact]
    public async Task Allowed_tool_runs_and_long_arguments_are_summarised()
    {
        var model = new ScriptedChatClient(Call("read_file", new { path = new string('a', 500) }), Say("ok"));
        var agent = new FactoryAgents(_ => model, new RoleAllowListPolicy(), _ledger).Create(Scope, ModelTier.Standard, "plan", Tools());

        await agent.RunAsync("go");

        var row = Assert.Single(_ledger.Events, e => e.Kind == LedgerKinds.ToolCall);
        Assert.Equal("allowed", row.Outcome);
        using var payload = JsonDocument.Parse(row.Payload!);
        Assert.Equal("<500 chars>", payload.RootElement.GetProperty("args").GetProperty("path").GetString());
        var result = model.Requests[1].SelectMany(m => m.Contents).OfType<FunctionResultContent>().Single();
        Assert.StartsWith("contents of", result.Result?.ToString());
    }

    [Fact]
    public async Task Decision_row_is_written_before_the_tool_runs_and_shares_call_id_and_digest()
    {
        var seenBefore = false;
        var tools = new List<AITool> { AIFunctionFactory.Create((string path) => { seenBefore = _ledger.Events.Any(e => e.Kind == LedgerKinds.ToolDecision); return "ok"; }, "read_file") };
        var model = new ScriptedChatClient(Call("read_file", new { path = "a.txt" }), Say("ok"));
        var agent = new FactoryAgents(_ => model, new RoleAllowListPolicy(), _ledger).Create(Scope, ModelTier.Standard, "plan", tools);

        await agent.RunAsync("go");

        Assert.True(seenBefore);
        var decision = Assert.Single(_ledger.Events, e => e.Kind == LedgerKinds.ToolDecision);
        var call = Assert.Single(_ledger.Events, e => e.Kind == LedgerKinds.ToolCall);
        Assert.Equal("allowed", decision.Outcome);
        using var d = JsonDocument.Parse(decision.Payload!);
        using var c = JsonDocument.Parse(call.Payload!);
        Assert.Equal(d.RootElement.GetProperty("call_id").GetString(), c.RootElement.GetProperty("call_id").GetString());
        Assert.Equal(d.RootElement.GetProperty("args_sha256").GetString(), c.RootElement.GetProperty("args_sha256").GetString());
        Assert.Equal(64, d.RootElement.GetProperty("args_sha256").GetString()!.Length);
        Assert.True(_ledger.Events.ToList().IndexOf(decision) < _ledger.Events.ToList().IndexOf(call));
    }

    [Fact]
    public async Task Decision_and_policy_denied_rows_carry_the_policy_that_decided()
    {
        var policy = Factory.Harness.Governance.AcsToolPolicy.Load(Factory.Harness.Governance.AcsToolPolicy.DefaultDirectory);
        var model = new ScriptedChatClient(Call("read_file", new { path = "a.txt" }), Call("write_file", new { path = "b.txt" }), Say("ok"));
        var agent = new FactoryAgents(_ => model, policy, _ledger).Create(Scope, ModelTier.Standard, "plan", Tools());

        await agent.RunAsync("go");

        var expected = policy.Loaded.Single(r => r.Role == Roles.TaskPlanner);
        var decision = Assert.Single(_ledger.Events, e => e.Kind == LedgerKinds.ToolDecision);
        var denied = Assert.Single(_ledger.Events, e => e.Kind == LedgerKinds.ToolCall && e.Outcome == "denied");
        foreach (var row in new[] { decision, denied })
        {
            using var doc = JsonDocument.Parse(row.Payload!);
            var p = doc.RootElement.GetProperty("policy");
            Assert.Equal((expected.File, expected.Source, expected.Hash, expected.Engine),
                (p.GetProperty("file").GetString(), p.GetProperty("source").GetString(), p.GetProperty("hash").GetString(), p.GetProperty("engine").GetString()));
            Assert.False(string.IsNullOrEmpty(p.GetProperty("rule").GetString()) && row == decision);
        }
    }

    [Fact]
    public async Task A_double_that_names_no_policy_leaves_the_policy_key_out()
    {
        var model = new ScriptedChatClient(Call("read_file", new { path = "a.txt" }), Say("ok"));
        var agent = new FactoryAgents(_ => model, new NoRefPolicy(), _ledger).Create(Scope, ModelTier.Standard, "plan", Tools());

        await agent.RunAsync("go");

        foreach (var row in _ledger.Events.Where(e => e.Kind is LedgerKinds.ToolDecision or LedgerKinds.ToolCall))
            Assert.False(JsonDocument.Parse(row.Payload!).RootElement.TryGetProperty("policy", out _));
    }

    private sealed class NoRefPolicy : IToolPolicy
    {
        public IReadOnlyList<PolicyRef> Loaded => [];
        public PolicyDecision Evaluate(string role, string toolName, IReadOnlyDictionary<string, object?> args) => PolicyDecision.Allow();
    }

    [Fact]
    public async Task Tool_does_not_run_when_the_decision_cannot_be_recorded()
    {
        var ledger = new ThrowingLedger(LedgerKinds.ToolDecision);
        var ran = false;
        var tools = new List<AITool> { AIFunctionFactory.Create((string path) => { ran = true; return "ok"; }, "read_file") };
        var model = new ScriptedChatClient(Call("read_file", new { path = "a.txt" }), Say("ok"));
        var agent = new FactoryAgents(_ => model, new RoleAllowListPolicy(), ledger).Create(Scope, ModelTier.Standard, "plan", tools);

        await agent.RunAsync("go");

        Assert.False(ran);
        Assert.Empty(ledger.Inner.Events);
        Assert.Single(model.Requests); // Terminate: the turn ended, the model was not asked again
    }

    [Fact]
    public async Task Failing_tool_is_ledgered_as_failed_with_the_decision_call_id_and_the_exception_propagates()
    {
        var tools = new List<AITool> { AIFunctionFactory.Create((string path) => { throw new InvalidOperationException("boom"); }, "read_file") };
        var model = new ScriptedChatClient(Call("read_file", new { path = "a.txt" }), Say("ok"));
        var agent = new FactoryAgents(_ => model, new RoleAllowListPolicy(), _ledger).Create(Scope, ModelTier.Standard, "plan", tools);

        await agent.RunAsync("go");

        // The function-invocation layer above the middleware turns the rethrown exception into the tool result the model
        // sees next: the exception is there, so the middleware rethrew it rather than returning a value in its place.
        var result = model.Requests[1].SelectMany(m => m.Contents).OfType<FunctionResultContent>().Single();
        var ex = Assert.IsType<InvalidOperationException>(result.Exception);
        Assert.Equal("boom", ex.Message);

        var decision = Assert.Single(_ledger.Events, e => e.Kind == LedgerKinds.ToolDecision);
        var call = Assert.Single(_ledger.Events, e => e.Kind == LedgerKinds.ToolCall);
        Assert.Equal("failed", call.Outcome);
        using var d = JsonDocument.Parse(decision.Payload!);
        using var c = JsonDocument.Parse(call.Payload!);
        Assert.Equal(d.RootElement.GetProperty("call_id").GetString(), c.RootElement.GetProperty("call_id").GetString());
        Assert.Equal("InvalidOperationException", c.RootElement.GetProperty("reason").GetString());
    }

    [Fact]
    public void Args_digest_ignores_key_order_at_every_level_and_changes_with_values()
    {
        static string Digest(string json) => CanonicalArgs.Sha256(JsonSerializer.Deserialize<Dictionary<string, object?>>(json)!);

        var a = Digest("""{"a":1,"b":{"x":"1","y":[1,{"q":1,"p":2}]}}""");
        var b = Digest("""{"b":{"y":[1,{"p":2,"q":1}],"x":"1"},"a":1}""");
        Assert.Equal(a, b);
        Assert.Matches("^[0-9a-f]{64}$", a);
        Assert.NotEqual(a, Digest("""{"a":2,"b":{"x":"1","y":[1,{"q":1,"p":2}]}}"""));
        Assert.NotEqual(a, Digest("""{"a":1,"b":{"x":"2","y":[1,{"q":1,"p":2}]}}"""));
    }

    private sealed class ThrowingLedger(string kind) : ILedger
    {
        public MemoryLedger Inner { get; } = new();

        public ValueTask AppendAsync(LedgerEvent e, CancellationToken ct = default) =>
            e.Kind == kind ? throw new IOException("disk full") : Inner.AppendAsync(e, ct);

        public IAsyncEnumerable<LedgerEvent> ReadAsync(string runId, CancellationToken ct = default) => Inner.ReadAsync(runId, ct);
    }
}
