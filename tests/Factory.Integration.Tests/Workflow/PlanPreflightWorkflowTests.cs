using Factory.Core;
using Factory.Harness;
using Factory.Integration.Tests.Support;
using Factory.S2;
using Microsoft.FSharp.Collections;
using Microsoft.FSharp.Core;
using Xunit;
using static Factory.Integration.Tests.Support.ScriptedChatClient;

namespace Factory.Integration.Tests.Workflow;

public class PlanPreflightWorkflowTests
{
    private sealed class NoHuman : IHumanChannel
    {
        public Task<MergeApprovalResponse> ApproveAsync(MergeApprovalRequest request, CancellationToken ct) => throw new InvalidOperationException("no approval expected");
    }

    private static Handover WithoutCodeAreas(Handover b) =>
        new(b.Id, b.Digest, ListModule.OfSeq(b.Elements.Select(e => new ElementSpec(e.Id, e.Name, ListModule.Empty<PathPattern>(), e.Risk, e.InScope, e.Repo, e.Why, e.Gaps, e.Kind))),
            b.Decisions, b.ProtectedPaths, b.EventVocabulary, b.Relationships, b.AcceptanceSpecs, b.WorkItem, b.DesignTokens, b.DesignVersion, b.AcceptanceCriteria,
            b.LoopSpecs, b.References, b.Contracts, b.Uncovered, b.ApiContracts, b.RequirementRisk, b.RequirementDataClass, b.Ui, b.Tests, b.ScenarioTests,
            b.ScenarioSkipped, b.Interfaces, b.ApiContractTexts, null, b.ApiScenarios, b.Entities, b.PropertyTests, FSharpOption<string>.None, FSharpList<HandoverUnit>.Empty, Microsoft.FSharp.Collections.FSharpList<string>.Empty, false, Microsoft.FSharp.Collections.FSharpList<Factory.Core.PObserveSpec>.Empty, null, Microsoft.FSharp.Collections.FSharpList<Factory.Core.ModelInvariant>.Empty, b.RelationshipDesigns, b.EventContracts);

    [Fact]
    public async Task An_element_without_a_code_area_ends_the_run_before_any_model_call()
    {
        var model = new ScriptedChatClient();
        using var h = await TeamHarness.CreateAsync(model, new Limits(8, 3), shapeHandover: WithoutCodeAreas);

        var result = await WorkflowHost.RunAsync(S2Workflow.Build(h.Services), new StartRun(TeamHarness.RunId, h.WriteHandoverJson()), new NoHuman(), default);

        Assert.Equal("plan_preflight", result!.Status);
        Assert.Contains("has no code area, own or inherited from its container", result.Detail);
        Assert.Contains("Suggest code areas", result.Detail);
        Assert.Empty(model.Requests);
        Assert.DoesNotContain(h.Rows(LedgerKinds.Plan), e => e.Outcome == "drafted");
    }

    [Fact]
    public async Task A_planner_that_repeats_its_errors_stops_after_two_attempts_not_three()
    {
        var model = new ScriptedChatClient();
        using var h = await TeamHarness.CreateAsync(model, new Limits(8, 3));
        model.Enqueue(Say("I could not plan this"), Say("still could not"), Say("nor now"), Say("nor now"));

        var result = await WorkflowHost.RunAsync(S2Workflow.Build(h.Services), new StartRun(TeamHarness.RunId, h.WriteHandoverJson()), new NoHuman(), default);

        Assert.Equal("plan_rejected", result!.Status);
        Assert.StartsWith("The planner repeated the same errors, so it stopped early:", result.Detail);
        Assert.Equal(2, h.Rows(LedgerKinds.Plan).Count(e => e.Outcome == "drafted"));
    }

    [Fact]
    public async Task The_planner_brief_lists_where_it_may_write()
    {
        var model = new ScriptedChatClient();
        using var h = await TeamHarness.CreateAsync(model, new Limits(8, 3));
        model.Enqueue(Say("x"), Say("x"));

        await WorkflowHost.RunAsync(S2Workflow.Build(h.Services), new StartRun(TeamHarness.RunId, h.WriteHandoverJson()), new NoHuman(), default);

        var first = string.Join("\n", model.Requests[0].Select(m => m.Text));
        Assert.Contains("## Where you may write", first);
        Assert.Contains("src/Fares.Data/**", first);
    }
}
