using System.Text.Json;
using Factory.Core;
using Factory.Harness;
using Factory.Integration.Tests.Support;
using Factory.S2;
using Factory.S2.Git;
using Microsoft.FSharp.Collections;
using Microsoft.FSharp.Core;
using Xunit;
using static Factory.Integration.Tests.Support.ScriptedChatClient;

namespace Factory.Integration.Tests.Teams;

/// G3: a failed unit parks the change run as a checkpoint (no PR, no ship-without), and a resume under a new approved design runs the
/// full check of the built units first. No live host.
public class CheckpointTests
{
    private const string Run = TeamHarness.RunId;
    private const string Db = "Fares Platform/Bookings DB";
    private const string Api = "Fares Platform/Fares API";

    private static HandoverUnit Unit(string id, int order, string touches) =>
        new(id, "item", order, FSharpOption<string>.None, FSharpList<string>.Empty, FSharpList<string>.Empty, FSharpList<string>.Empty, ListModule.OfSeq([touches]));

    private static Handover Change(Handover b, params HandoverUnit[] units) =>
        new(b.Id, b.Digest, b.Elements, b.Decisions, b.ProtectedPaths, b.EventVocabulary, b.Relationships, b.AcceptanceSpecs, b.WorkItem, b.DesignTokens, b.DesignVersion,
            b.AcceptanceCriteria, b.LoopSpecs, b.References, b.Contracts, b.Uncovered, b.ApiContracts, b.RequirementRisk, b.RequirementDataClass, b.Ui, b.Tests,
            b.ScenarioTests, b.ScenarioSkipped, b.Interfaces, b.ApiContractTexts, b.Dependencies, b.ApiScenarios, b.Entities, b.PropertyTests,
            FSharpOption<string>.Some("orders-module"), ListModule.OfSeq(units), FSharpList<string>.Empty, false, Microsoft.FSharp.Collections.FSharpList<Factory.Core.PObserveSpec>.Empty, null, Microsoft.FSharp.Collections.FSharpList<Factory.Core.ModelInvariant>.Empty, b.RelationshipDesigns, b.EventContracts);

    private static string Plan(Handover h, string verifyOfSecond) => JsonSerializer.Serialize(new
    {
        handover = new { id = h.Id, digest = h.Digest },
        tasks = new object[]
        {
            new { id = "T-001", title = "first unit", instructions = "i", elements = new[] { Db }, writes = new[] { "src/Fares.Data/**" }, testWrites = new[] { "tests/Fares.Data.Tests/**" },
                  dependsOn = Array.Empty<string>(), covers = new[] { "D-0001" }, verify = new[] { new { name = "has first", kind = "invariant", run = "sh tests/Fares.Data.Tests/has_first.sh", timeoutSeconds = 30 } } },
            new { id = "T-002", title = "second unit", instructions = "i", elements = new[] { Api }, writes = new[] { "src/Fares.Api/**" }, testWrites = new[] { "tests/Fares.Api.Tests/**" },
                  dependsOn = Array.Empty<string>(), covers = Array.Empty<string>(), verify = new[] { new { name = "second needs first", kind = "invariant", run = "sh tests/Fares.Api.Tests/second.sh", timeoutSeconds = 30 } } },
        },
    });

    /// A change of two units on the integration branch: u1 has two commits, u2 one, with an unrelated commit between.
    private sealed class Built(TeamHarness h, string[] shas)
    {
        public TeamHarness H => h;
        public string U1First => shas[0];
        public string U2 => shas[1];
        public string U1Second => shas[2];
        public string Branch => GitWorkspace.IntegrationBranch(Run);
        public string Wt => h.Services.Git.IntegrationPath(Run);
    }

    private static async Task<Built> BuildAsync(string verifyOfSecond, IPullRequests? prs = null)
    {
        var h = await TeamHarness.CreateAsync(new ScriptedChatClient(), new Limits(8, 3), pullRequests: prs, seedRepo: repo =>
        {
            Directory.CreateDirectory(Path.Combine(repo, "tests", "Fares.Api.Tests"));
            File.WriteAllText(Path.Combine(repo, "tests", "Fares.Data.Tests", "has_first.sh"), "test -f src/Fares.Data/first.txt\n");
            File.WriteAllText(Path.Combine(repo, "tests", "Fares.Api.Tests", "second.sh"), verifyOfSecond + "\n");
        });
        var change = Change(h.Handover, Unit("u1", 1, Db), Unit("u2", 2, Api));
        Directory.CreateDirectory(Path.GetDirectoryName(h.Services.Settings.Workspace.HandoverCopyPath(Run))!);
        await File.WriteAllTextAsync(h.Services.Settings.Workspace.HandoverCopyPath(Run), Core.Core.HandoverJson(change));
        await File.WriteAllTextAsync(h.Services.Settings.Workspace.PlanPath(Run), Plan(change, verifyOfSecond));
        var wt = h.Services.Git.IntegrationPath(Run);
        var shas = new List<string>();
        async Task Commit(string file, string unit)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(wt, file))!);
            await File.WriteAllTextAsync(Path.Combine(wt, file), file + "\n");
            await h.GitIn(wt, "add", "-A");
            await h.GitIn(wt, "commit", "-q", "-m", $"work on {file}" + (unit.Length > 0 ? $"\n\nfactory-run: {Run}\nfactory-unit: {unit}" : ""));
            shas.Add((await h.GitIn(wt, "rev-parse", "HEAD")).Output.Trim());
        }
        await Commit("src/Fares.Data/first.txt", "u1");
        await Commit("src/Fares.Api/second.txt", "u2");
        await Commit("src/Fares.Data/first-more.txt", "u1");
        await Commit("src/Fares.Data/plain.txt", ""); // no trailer: not any unit's
        return new Built(h, [.. shas.Take(3)]);
    }

    private static PlannedTask Plan1(TeamHarness h, string id) =>
        RunFiles.ValidatedPlan(h.Services.Settings, Run).Plan.Tasks.Single(t => t.Id.Value == id);

    private static ApprovedRegistry Approved(Built b, string? from) =>
        new("orders-module", "https://x/pullrequest/1", new string('b', 40), b.Wt) { ReapprovedFrom = from };

    [Fact]
    public async Task A_resume_with_a_new_approved_head_runs_the_full_check_and_a_failing_unit_gate_is_another_checkpoint()
    {
        // u2's gate needs u1's file; S2's full check finds it missing.
        var b = await BuildAsync("test -f src/Fares.Data/nope.txt");
        using var _ = b.H;
        await b.H.Services.LogAsync(Run, UnitReport.Stage, LedgerKinds.UnitGate, "passed", UnitReport.Payload(Unit("u1", 1, Db), [Plan1(b.H, "T-001")]));
        await b.H.Services.LogAsync(Run, UnitReport.Stage, LedgerKinds.UnitGate, "passed", UnitReport.Payload(Unit("u2", 2, Api), [Plan1(b.H, "T-002")]));

        var end = await Checkpoint.ResumeGateAsync(b.H.Services, Run, Approved(b, from: new string('a', 40)), default);

        Assert.Equal("checkpoint", end!.Status);
        Assert.Contains("the full check of the units built so far against the re-approved design bbbbbbbbbb failed", end.Detail);
        Assert.Contains("second needs first", end.Detail);
        Assert.EndsWith($"Next: fix the design on change/orders-module, re-send, approve the new head on the PR, then re-run with --run-id {Run}", end.Detail);
        var re = Assert.Single(b.H.Rows(LedgerKinds.RegistryReapproved));
        using var doc = JsonDocument.Parse(re.Payload!);
        Assert.Equal(new string('a', 40), doc.RootElement.GetProperty("from").GetString());
        Assert.Equal(new string('b', 40), doc.RootElement.GetProperty("to").GetString());
        Assert.Equal("full_check", Assert.Single(b.H.Rows(LedgerKinds.Checkpoint)).Outcome);
    }

    [Fact]
    public async Task A_resume_with_a_new_approved_head_goes_on_when_the_full_check_passes()
    {
        var b = await BuildAsync("test -f src/Fares.Api/second.txt");
        using var _ = b.H;
        await b.H.Services.LogAsync(Run, UnitReport.Stage, LedgerKinds.UnitGate, "passed", UnitReport.Payload(Unit("u1", 1, Db), [Plan1(b.H, "T-001")]));
        await b.H.Services.LogAsync(Run, UnitReport.Stage, LedgerKinds.UnitGate, "passed", UnitReport.Payload(Unit("u2", 2, Api), [Plan1(b.H, "T-002")]));

        Assert.Null(await Checkpoint.ResumeGateAsync(b.H.Services, Run, Approved(b, from: new string('a', 40)), default));
        Assert.Single(b.H.Rows(LedgerKinds.RegistryReapproved));
        Assert.Empty(b.H.Rows(LedgerKinds.Checkpoint));
    }

    private static async Task PassGatesAsync(Built b)
    {
        await b.H.Services.LogAsync(Run, UnitReport.Stage, LedgerKinds.UnitGate, "passed", UnitReport.Payload(Unit("u1", 1, Db), [Plan1(b.H, "T-001")]));
        await b.H.Services.LogAsync(Run, UnitReport.Stage, LedgerKinds.UnitGate, "passed", UnitReport.Payload(Unit("u2", 2, Api), [Plan1(b.H, "T-002")]));
    }

    [Fact]
    public async Task A_reapproved_resume_keeps_the_stored_plan_restamped_with_the_new_digest_and_re_plans_nothing()
    {
        var b = await BuildAsync("test -f src/Fares.Api/second.txt");
        using var _ = b.H;
        await PassGatesAsync(b);
        var copy = b.H.Services.Settings.Workspace.HandoverCopyPath(Run);
        var oldDigest = b.H.Handover.Digest;
        await File.WriteAllTextAsync(copy, (await File.ReadAllTextAsync(copy)).Replace(oldDigest, "digest-of-S2"));
        var planBefore = await File.ReadAllTextAsync(b.H.Services.Settings.Workspace.PlanPath(Run));

        var end = await Checkpoint.ResumeGateAsync(b.H.Services, Run, Approved(b, from: new string('a', 40)), default);

        Assert.Null(end); // goes on: no planner call, built tasks keep their ids
        var plan = await File.ReadAllTextAsync(b.H.Services.Settings.Workspace.PlanPath(Run));
        Assert.Contains("digest-of-S2", plan);
        Assert.Equal(planBefore.Replace(oldDigest, "digest-of-S2"), plan);
        Assert.Empty(b.H.Rows(LedgerKinds.Plan)); // nothing drafted
        using var doc = JsonDocument.Parse(Assert.Single(b.H.Rows(LedgerKinds.RegistryReapproved)).Payload!);
        Assert.Equal(oldDigest, doc.RootElement.GetProperty("planDigestFrom").GetString());
        Assert.Equal("digest-of-S2", doc.RootElement.GetProperty("planDigestTo").GetString());
        RunFiles.ValidatedPlan(b.H.Services.Settings, Run); // valid against the S2 handover
    }

    [Fact]
    public async Task A_reapproved_resume_where_a_built_tasks_element_was_removed_parks_naming_the_task()
    {
        var b = await BuildAsync("test -f src/Fares.Api/second.txt");
        using var _ = b.H;
        await PassGatesAsync(b);
        var planPath = b.H.Services.Settings.Workspace.PlanPath(Run);
        var before = (await File.ReadAllTextAsync(planPath)).Replace(Db, "Fares Platform/Removed Thing");
        await File.WriteAllTextAsync(planPath, before);

        var end = await Checkpoint.ResumeGateAsync(b.H.Services, Run, Approved(b, from: new string('a', 40)), default);

        Assert.Equal("checkpoint", end!.Status);
        Assert.Contains("the design change needs a re-plan: task T-001 (element Fares Platform/Removed Thing is no longer in the design) no longer map", end.Detail);
        Assert.Contains("Next: fix the design on change/orders-module", end.Detail);
        Assert.Equal(before, await File.ReadAllTextAsync(planPath)); // left as it was
        Assert.Equal("replan", Assert.Single(b.H.Rows(LedgerKinds.Checkpoint)).Outcome);
        Assert.Empty(b.H.Rows(LedgerKinds.Verify)); // no full check ran
    }

    [Fact]
    public async Task A_resume_under_the_same_head_runs_no_full_check_and_records_no_reapproval()
    {
        var b = await BuildAsync("test -f src/Fares.Data/nope.txt");
        using var _ = b.H;
        Assert.Null(await Checkpoint.ResumeGateAsync(b.H.Services, Run, Approved(b, from: null), default));
        Assert.Empty(b.H.Rows(LedgerKinds.RegistryReapproved));
        Assert.Empty(b.H.Rows(LedgerKinds.Verify));
    }

    [Fact]
    public void The_drift_message_names_the_new_commits_on_main_and_the_step()
    {
        var text = Checkpoint.DriftMessage("r1", "orders-module", ["abc1234 Add billing design", "def5678 Fix claim names"]);
        Assert.Equal("registry main has moved since this design was approved; new on main: abc1234 Add billing design; def5678 Fix claim names. " +
            "Next: bring main into change/orders-module (designc), re-send, approve, then re-run with --run-id r1", text);
    }

    [Fact]
    public async Task A_failed_unit_parks_the_change_run_as_a_checkpoint_with_no_pr_and_no_ship_without()
    {
        var model = new ScriptedChatClient();
        using var h = await TeamHarness.CreateAsync(model, new Limits(8, 2), seedRepo: repo =>
            File.WriteAllText(Path.Combine(repo, "tests", "Fares.Data.Tests", "never.sh"), "test -f does-not-exist\n"));
        var change = Change(h.Handover, Unit("u1", 1, Db));
        var path = Path.Combine(h.StateDir, "change-handover.json");
        Directory.CreateDirectory(h.StateDir);
        await File.WriteAllTextAsync(path, Core.Core.HandoverJson(change));
        var plan = JsonSerializer.Serialize(new
        {
            handover = new { id = change.Id, digest = change.Digest },
            tasks = new[] { new { id = "T-001", title = "t", instructions = "i", elements = new[] { Db }, writes = new[] { "src/Fares.Data/**" }, testWrites = new[] { "tests/Fares.Data.Tests/**" },
                dependsOn = Array.Empty<string>(), covers = new[] { "D-0001" }, verify = new[] { new { name = "never passes", kind = "invariant", run = "sh tests/Fares.Data.Tests/never.sh", timeoutSeconds = 30 } } } },
        });
        const string NewFile = "src/Fares.Data/BookingStatus.cs";
        model.Enqueue(
            SubmitPlan(plan), Say("submitted"),
            Say("Approach: try"),
            Call("declare_done", new { summary = "tests" }), Say("done"),
            Call("write_file", new { path = NewFile, content = "// 1\n" }), Call("declare_done", new { summary = "1" }), Say("done"),
            Call("write_file", new { path = NewFile, content = "// 2\n" }), Call("declare_done", new { summary = "2" }), Say("done"));

        var result = await WorkflowHost.RunAsync(S2Workflow.Build(h.Services), new StartRun(Run, path), new NoHuman(), default);

        Assert.NotNull(result);
        Assert.Equal("checkpoint", result!.Status);
        Assert.Contains("unit u1 failed its gates", result.Detail);
        Assert.Contains("Next: the task used all its verify attempts without passing; re-run with --run-id " + Run + " and a higher FACTORY_MAX_VERIFY_ATTEMPTS", result.Detail);
        Assert.DoesNotContain("fix the design on change", result.Detail);
        Assert.DoesNotContain("unit drop", result.Detail);
        var row = Assert.Single(h.Rows(LedgerKinds.Checkpoint));
        Assert.Equal("unit", row.Outcome);
        Assert.Equal("failed", Assert.Single(h.Rows(LedgerKinds.UnitGate)).Outcome);
        Assert.DoesNotContain(h.Rows(LedgerKinds.Run), e => e.Outcome == "failed");
        Assert.Empty(Directory.GetFiles(Path.Combine(h.StateDir, "runs", Run), "*.pr.md")); // a checkpoint opens no code PR
        Assert.DoesNotContain("\n", UnitReport.OneLine("a\nb")); // the failure sits on one line
    }

    private sealed class NoHuman : IHumanChannel
    {
        public Task<MergeApprovalResponse> ApproveAsync(MergeApprovalRequest request, CancellationToken ct) => throw new InvalidOperationException("no approval expected");
    }
}
