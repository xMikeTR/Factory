using Factory.Core;
using Factory.Harness;
using Factory.Integration.Tests.Support;
using Factory.S2;
using Factory.S2.Git;
using Factory.S2.Teams;
using Microsoft.FSharp.Collections;
using Microsoft.FSharp.Core;
using Xunit;
using static Factory.Integration.Tests.Support.ScriptedChatClient;

namespace Factory.Integration.Tests.Teams;

/// F1: what a change handover's units add to a run: the commit trailer, the branch, the PR text.
public class UnitChangeTests
{
    private const string NewFile = "src/Fares.Data/BookingStatus.cs";

    private static HandoverUnit Unit(string id, int order, string? jira) =>
        new(id, "item", order, jira is null ? FSharpOption<string>.None : FSharpOption<string>.Some(jira),
            FSharpList<string>.Empty, FSharpList<string>.Empty, FSharpList<string>.Empty, FSharpList<string>.Empty);

    private static Handover Change(Handover b, params HandoverUnit[] units) =>
        new(b.Id, b.Digest, b.Elements, b.Decisions, b.ProtectedPaths, b.EventVocabulary, b.Relationships, b.AcceptanceSpecs, b.WorkItem, b.DesignTokens, b.DesignVersion,
            b.AcceptanceCriteria, b.LoopSpecs, b.References, b.Contracts, b.Uncovered, b.ApiContracts, b.RequirementRisk, b.RequirementDataClass, b.Ui, b.Tests,
            b.ScenarioTests, b.ScenarioSkipped, b.Interfaces, b.ApiContractTexts, b.Dependencies, b.ApiScenarios, b.Entities, b.PropertyTests,
            FSharpOption<string>.Some("orders-module"), ListModule.OfSeq(units), FSharpList<string>.Empty, false, Microsoft.FSharp.Collections.FSharpList<Factory.Core.PObserveSpec>.Empty, null, Microsoft.FSharp.Collections.FSharpList<Factory.Core.ModelInvariant>.Empty, b.RelationshipDesigns, b.EventContracts);

    private static ScriptedChatClient Script() => new(
        Call("list_files", new { directory = "src/Fares.Data" }), Say("Approach: add BookingStatus.cs"),
        Call("declare_done", new { summary = "verify block already fails" }), Say("done"),
        Call("write_file", new { path = NewFile, content = "public enum BookingStatus { Draft }\n" }),
        Call("declare_done", new { summary = "added" }), Say("done"));

    [Theory]
    [InlineData("wi-order-table", true)]
    [InlineData(null, false)]
    public async Task A_commit_carries_the_unit_trailer_only_when_the_task_has_a_unit(string? unit, bool trailer)
    {
        using var h = await TeamHarness.CreateAsync(Script(), new Limits(8, 3));
        var task = Plans.Task("T-001", Plans.Auto("file exists", $"test -f {NewFile}"));
        if (unit is not null)
            task = new PlannedTask(task.Id, task.Title, task.Instructions, task.Elements, task.Writes, task.TestWrites, task.DependsOn, task.Covers, task.Verify, FSharpOption<string>.Some(unit));

        var result = await new TeamRunner(h.Services, h.Handover, TeamHarness.RunId).RunAsync(TeamHarness.TeamOf(task), new Dictionary<string, DecisionAnswer>(), default);

        Assert.Equal(TeamStatus.Passed, result.Status);
        var log = await h.GitIn(h.Services.Git.IntegrationPath(TeamHarness.RunId), "log", "--format=%B");
        Assert.Contains("factory-run: " + TeamHarness.RunId, log.Output);
        Assert.Equal(trailer, log.Output.Contains("factory-unit: wi-order-table"));
        Assert.Equal(trailer, log.Output.Contains("factory-unit:"));
    }

    [Fact]
    public void The_integration_branch_is_the_change_branch_when_the_handover_names_a_change()
    {
        var run = "20261201-unit-branch-test";
        var before = GitWorkspace.ChangeOf;
        try
        {
            GitWorkspace.ChangeOf = id => id == run ? "orders-module" : before(id);
            Assert.Equal("change/orders-module", GitWorkspace.IntegrationBranch(run));
            Assert.Equal($"factory/other-run/integration", GitWorkspace.IntegrationBranch("other-run"));
        }
        finally { GitWorkspace.ChangeOf = before; }
    }

    [Fact]
    public async Task The_change_name_is_read_from_the_stored_handover_copy_and_an_old_copy_has_none()
    {
        using var h = await TeamHarness.CreateAsync(Script(), new Limits(8, 3));
        Assert.Null(ServiceWiring.ChangeNameOf(h.WriteHandoverJson()));
        var path = Path.Combine(h.StateDir, "change-handover.json");
        await File.WriteAllTextAsync(path, Core.Core.HandoverJson(Change(h.Handover, Unit("a", 1, null))));
        Assert.Equal("orders-module", ServiceWiring.ChangeNameOf(path));
        Assert.Null(ServiceWiring.ChangeNameOf(Path.Combine(h.StateDir, "missing.json")));
    }

    private static LedgerEvent Gate(string unit, int order, string outcome, int tasks, int checks) =>
        new("run-1", "s2", UnitReport.Stage, LedgerKinds.UnitGate, Outcome: outcome,
            Payload: System.Text.Json.JsonSerializer.Serialize(new { unit, order, kind = "item", jira = (string?)null, tasks = Enumerable.Range(1, tasks).Select(i => $"T-{i}"), checks }));

    [Fact]
    public async Task The_pr_title_and_per_unit_table_land_in_the_dry_run_pr_body()
    {
        using var h = await TeamHarness.CreateAsync(Script(), new Limits(8, 3));
        var change = Change(h.Handover, Unit("wi-order-table", 1, "ORD-101"), Unit("RE-ORD-1", 2, "ORD-102"), Unit("wi-order-escalation", 3, null));
        var gates = UnitReport.Gates([Gate("wi-order-table", 1, "passed", 2, 3), Gate("RE-ORD-1", 2, "failed", 1, 1)]);

        var title = UnitReport.Title(change, 4);
        var dir = Path.Combine(h.StateDir, "dry-pr");
        var url = await new DryRunPullRequests(dir).EnsurePullRequestAsync("change/orders-module", "main", title, "Summary\n\n" + UnitReport.Section(change, gates), default);

        Assert.Equal("[factory] change/orders-module: 3 units", title);
        var text = await File.ReadAllTextAsync(Path.Combine(dir, "change_orders-module.pr.md"));
        Assert.StartsWith("# [factory] change/orders-module: 3 units", text);
        Assert.Contains("change/orders-module -> main", text);
        Assert.Contains("| Unit | Jira | Gates | Outcome |", text);
        Assert.Contains("| wi-order-table | ORD-101 | 3 verify checks over 2 tasks | passed |", text);
        Assert.Contains("| RE-ORD-1 | ORD-102 | 1 verify checks over 1 task | failed |", text);
        Assert.Contains("| wi-order-escalation | - | - | not built |", text);
        Assert.True(text.IndexOf("wi-order-table", StringComparison.Ordinal) < text.IndexOf("RE-ORD-1", StringComparison.Ordinal));
        Assert.EndsWith("change_orders-module.pr.md", new Uri(url).LocalPath);
    }

    [Fact]
    public async Task A_one_item_handover_keeps_its_old_title_and_gets_no_unit_table()
    {
        using var h = await TeamHarness.CreateAsync(Script(), new Limits(8, 3));
        Assert.Equal($"[factory] {h.Handover.Id}: 4 tasks", UnitReport.Title(h.Handover, 4));
        Assert.Equal("", UnitReport.Section(h.Handover, UnitReport.Gates([])));
    }
}
