using Factory.Core;
using Factory.Harness;
using Factory.Integration.Tests.Support;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Xunit;
using static Factory.Integration.Tests.Support.ScriptedChatClient;

namespace Factory.Integration.Tests.Agents;

/// A refused call (by the policy or by the tool itself) must not spend the turn's tool-call budget, and refusals have a bound of their own.
public class RefusedCallsBudgetTests
{
    private static readonly AgentScope Scope = new("run-1", Roles.Implementer, "team-T-001", "T-001");

    private sealed class Policy(params string[] denied) : IToolPolicy
    {
        public IReadOnlyList<PolicyRef> Loaded => [];
        public PolicyDecision Evaluate(string role, string toolName, IReadOnlyDictionary<string, object?> args) =>
            denied.Contains(toolName) ? PolicyDecision.Deny("no") : PolicyDecision.Allow();
    }

    private int _reads, _commands;

    private IList<AITool> Tools() =>
    [
        AIFunctionFactory.Create((string path) => { _reads++; return $"contents of {path}"; }, "read_file"),
        AIFunctionFactory.Create((string command) => { _commands++; return "DENIED: only these commands are allowed: dotnet"; }, "run_command"),
    ];

    private static ChatResponse Batch(params (string Tool, object Args)[] calls) =>
        new(new ChatMessage(ChatRole.Assistant, calls.Select(c => (AIContent)new FunctionCallContent(Guid.NewGuid().ToString("N"), c.Tool,
            c.Args.GetType().GetProperties().ToDictionary(p => p.Name, p => p.GetValue(c.Args)))).ToList()));

    private static ChatResponse Refuse(int i) => Call("run_command", new { command = $"find d{i}" });
    private static ChatResponse Read(int i) => Call("read_file", new { path = $"f{i}.cs" });

    private async Task<MemoryLedger> RunAsync(ScriptedChatClient model, TurnBudget budget, IToolPolicy? policy = null)
    {
        var ledger = new MemoryLedger();
        await new FactoryAgents(_ => model, policy ?? new Policy(), ledger).Create(Scope, ModelTier.Standard, "implement", Tools(), budget).RunAsync("go");
        return ledger;
    }

    [Fact]
    public async Task Calls_the_tool_refuses_do_not_spend_the_call_budget()
    {
        var model = new ScriptedChatClient([.. Enumerable.Range(0, 8).Select(Refuse), .. Enumerable.Range(0, 15).Select(Read), Say("never reached")]);
        var budget = new TurnBudget();

        await RunAsync(model, budget);

        Assert.Equal(15, _reads);
        Assert.Equal(15, budget.Calls);
        Assert.True(budget.Exhausted);
    }

    /// The batch arrives in one reply, so no warning can help: refused calls in it must still leave the room for the others.
    [Fact]
    public async Task A_batch_of_refused_and_allowed_calls_in_one_reply_is_counted_by_the_allowed_ones_only()
    {
        var batch = Batch([.. Enumerable.Range(0, 8).Select(i => ("run_command", (object)new { command = $"find d{i}" })),
            .. Enumerable.Range(0, 14).Select(i => ("read_file", (object)new { path = $"f{i}.cs" }))]);
        var model = new ScriptedChatClient(batch, Say("done"));
        var budget = new TurnBudget();

        await RunAsync(model, budget);

        Assert.Equal(14, _reads);
        Assert.Equal(14, budget.Calls);
        Assert.False(budget.Exhausted);
        Assert.Equal(2, model.Requests.Count); // the turn went on to the model's closing reply
    }

    [Fact]
    public async Task Differing_refused_calls_end_the_turn_and_the_ledger_says_refusals_not_the_call_cap()
    {
        var model = new ScriptedChatClient([.. Enumerable.Range(0, 40).Select(Refuse), Say("never reached")]);
        var budget = new TurnBudget();

        var ledger = await RunAsync(model, budget);

        Assert.False(budget.Exhausted);
        Assert.True(model.Requests.Count <= 12);
        Assert.Contains(ledger.Events, e => e.Kind == LedgerKinds.ToolCall && e.Outcome == "refusal_capped");
        Assert.DoesNotContain(ledger.Events, e => e.Kind == LedgerKinds.ToolCall && e.Outcome == "capped");
    }

    [Fact]
    public async Task Calls_the_policy_denies_count_towards_the_same_refusal_bound()
    {
        var model = new ScriptedChatClient([.. Enumerable.Range(0, 40).Select(i => Call("write_file", new { path = $"a{i}.cs" })), Say("never reached")]);
        var tools = new List<AITool> { AIFunctionFactory.Create((string path) => "ok", "write_file") };
        var ledger = new MemoryLedger();

        await new FactoryAgents(_ => model, new Policy("write_file"), ledger).Create(Scope, ModelTier.Standard, "implement", tools, new TurnBudget()).RunAsync("go");

        Assert.True(model.Requests.Count <= 12);
        Assert.Contains(ledger.Events, e => e.Kind == LedgerKinds.ToolCall && e.Outcome == "refusal_capped");
    }

    /// Calls after the bound, in the same reply, do not run.
    [Fact]
    public async Task Calls_after_the_refusal_bound_in_the_same_reply_do_not_run()
    {
        var batch = Batch([.. Enumerable.Range(0, 30).Select(i => ("run_command", (object)new { command = $"find d{i}" })),
            ("read_file", new { path = "late.cs" })]);
        var model = new ScriptedChatClient(batch, Say("never reached"));

        await RunAsync(model, new TurnBudget());

        Assert.Equal(0, _reads);
        Assert.True(_commands <= 12);
    }

    [Fact]
    public async Task A_successful_call_does_not_reset_the_refusal_bound_for_the_turn()
    {
        var model = new ScriptedChatClient([.. Enumerable.Range(0, 30).SelectMany(i => new[] { Refuse(i), Read(i) }), Say("never reached")]);
        var budget = new TurnBudget();

        await RunAsync(model, budget);

        Assert.False(budget.Exhausted);
        Assert.True(_commands <= 12);
    }
}
