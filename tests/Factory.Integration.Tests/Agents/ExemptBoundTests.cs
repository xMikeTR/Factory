using Xunit;
using Factory.Core;
using Factory.Harness;
using Factory.Integration.Tests.Support;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using static Factory.Integration.Tests.Support.ScriptedChatClient;

namespace Factory.Integration.Tests.Agents;

/// Exempt tools (check_quality) do not spend the tool-call cap, so they get a bound of their own: no tool may loop without end.
public class ExemptBoundTests
{
    private static readonly AgentScope Scope = new("run-1", Roles.Implementer, "team-T-001", "T-001");
    private sealed class AllowAll : IToolPolicy
    {
        public IReadOnlyList<PolicyRef> Loaded => [];
        public PolicyDecision Evaluate(string role, string toolName, IReadOnlyDictionary<string, object?> args) => PolicyDecision.Allow();
    }

    private int _quality;

    private AIAgent Agent(ScriptedChatClient model, TurnBudget budget, MemoryLedger? ledger = null) =>
        new FactoryAgents(_ => model, new AllowAll(), ledger ?? new MemoryLedger()).Create(Scope, ModelTier.Standard, "implement",
            [AIFunctionFactory.Create(() => { _quality++; return "no quality findings"; }, "check_quality")], budget);

    private static ScriptedChatClient Forever(int n) => new([.. Enumerable.Range(0, n).Select(_ => Call("check_quality")), Say("never reached")]);

    [Fact]
    public async Task An_exempt_tool_cannot_be_called_without_end()
    {
        var model = Forever(200);
        var budget = new TurnBudget(15, 12, new HashSet<string> { "check_quality" });

        await Agent(model, budget).RunAsync("go");

        Assert.True(_quality <= 30, $"check_quality ran {_quality} times");
        Assert.True(budget.ExemptExhausted);
        Assert.False(budget.Exhausted);
        Assert.True(model.Remaining > 100);
    }

    [Fact]
    public async Task The_exempt_bound_is_ledgered_as_its_own_outcome()
    {
        var ledger = new MemoryLedger();
        await Agent(Forever(200), new TurnBudget(15, 12, new HashSet<string> { "check_quality" }, maxExemptCalls: 5), ledger).RunAsync("go");

        Assert.Equal(5, _quality);
        Assert.Contains(ledger.Events, e => e.Kind == LedgerKinds.ToolCall && e.Outcome == "exempt_capped");
    }

    [Fact]
    public void Three_repeats_in_a_row_end_the_turn_and_a_change_starts_the_count_again()
    {
        var budget = new TurnBudget(15, 12, new HashSet<string> { "check_quality" });
        Assert.False(budget.Repeated());
        Assert.False(budget.Repeated());
        budget.Changed();
        Assert.False(budget.Repeated());
        Assert.False(budget.Repeated());
        Assert.False(budget.RepeatsExhausted);
        Assert.True(budget.Repeated());
        Assert.True(budget.RepeatsExhausted);
    }

    [Fact]
    public async Task The_turn_ends_when_the_repeat_bound_is_reached_without_another_model_request()
    {
        var model = Forever(20);
        var budget = new TurnBudget(15, 12, new HashSet<string> { "check_quality" });
        var tool = AIFunctionFactory.Create(() => { _quality++; budget.Repeated(); return "same"; }, "check_quality");

        await new FactoryAgents(_ => model, new AllowAll(), new MemoryLedger()).Create(Scope, ModelTier.Standard, "implement", [tool], budget).RunAsync("go");

        Assert.Equal(3, _quality);
        Assert.True(budget.RepeatsExhausted);
        Assert.Equal(3, model.Requests.Count);
    }
}
