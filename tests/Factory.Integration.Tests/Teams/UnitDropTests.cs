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

/// F2: ship a change without one unit (`factory-s2 unit drop`), and the run that waits for a person when a unit fails. No live GitHub.
public class UnitDropTests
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
            FSharpOption<string>.Some("orders-module"), ListModule.OfSeq(units), FSharpList<string>.Empty, false, Microsoft.FSharp.Collections.FSharpList<Factory.Core.PObserveSpec>.Empty);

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
        Directory.CreateDirectory(Path.GetDirectoryName(h.Services.Settings.HandoverCopyPath(Run))!);
        await File.WriteAllTextAsync(h.Services.Settings.HandoverCopyPath(Run), Core.Core.HandoverJson(change));
        await File.WriteAllTextAsync(h.Services.Settings.PlanPath(Run), Plan(change, verifyOfSecond));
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

    private static Task<UnitDrop.Result> Drop(Built b, string unit, IMergedPullRequests? host = null) =>
        UnitDrop.RunAsync(b.H.Services, Run, unit, host, push: false, default);

    private sealed class MergedHost : IMergedPullRequests
    {
        public Task<string?> MergedPullRequestAsync(string head, CancellationToken ct) => Task.FromResult<string?>("https://example.test/pr/1");
    }

    [Fact]
    public async Task Drop_reverts_only_that_units_commits_newest_first_and_keeps_history()
    {
        var b = await BuildAsync("test -f src/Fares.Api/second.txt");
        using var _ = b.H;
        var before = (await b.H.GitIn(b.Wt, "rev-list", "--count", "HEAD")).Output.Trim();

        var r = await Drop(b, "u1");

        Assert.Null(r.Refusal);
        Assert.Equal([b.U1Second, b.U1First], r.Reverted);
        Assert.False(File.Exists(Path.Combine(b.Wt, "src/Fares.Data/first.txt")));
        Assert.False(File.Exists(Path.Combine(b.Wt, "src/Fares.Data/first-more.txt")));
        Assert.True(File.Exists(Path.Combine(b.Wt, "src/Fares.Api/second.txt")), "another unit's work stays");
        Assert.True(File.Exists(Path.Combine(b.Wt, "src/Fares.Data/plain.txt")), "a commit with no trailer stays");
        Assert.Equal(int.Parse(before) + 2, int.Parse((await b.H.GitIn(b.Wt, "rev-list", "--count", "HEAD")).Output.Trim()));
        var subjects = (await b.H.GitIn(b.Wt, "log", "-2", "--format=%s")).Output.Trim().Split('\n');
        Assert.Equal(["Revert \"work on src/Fares.Data/first.txt\"", "Revert \"work on src/Fares.Data/first-more.txt\""], subjects); // first.txt reverted last (so it is on top)
        var row = Assert.Single(b.H.Rows(LedgerKinds.UnitDropped));
        using var doc = JsonDocument.Parse(row.Payload!);
        Assert.Equal("u1", doc.RootElement.GetProperty("unit").GetString());
        Assert.Equal(Run, doc.RootElement.GetProperty("run").GetString());
        Assert.Equal([b.U1Second, b.U1First], doc.RootElement.GetProperty("reverted").EnumerateArray().Select(e => e.GetString()));
    }

    [Fact]
    public async Task Drop_runs_again_the_gates_of_the_later_units_and_ledgers_the_result()
    {
        // u2's gate needs u1's file: it held when u2 was built, and fails once u1 is gone.
        var b = await BuildAsync("test -f src/Fares.Data/first.txt");
        using var _ = b.H;
        await b.H.Services.LogAsync(Run, UnitReport.Stage, LedgerKinds.UnitGate, "passed", UnitReport.Payload(Unit("u1", 1, Db), [Plan1(b.H, "T-001")]));
        await b.H.Services.LogAsync(Run, UnitReport.Stage, LedgerKinds.UnitGate, "passed", UnitReport.Payload(Unit("u2", 2, Api), [Plan1(b.H, "T-002")]));

        var r = await Drop(b, "u1");

        var gate = Assert.Single(r.Regated);
        Assert.Equal(("u2", "failed"), (gate.Unit, gate.Outcome));
        Assert.Contains("second needs first failed", gate.Failure);
        var latest = UnitReport.Gates(b.H.Rows(LedgerKinds.UnitGate));
        Assert.Equal("failed", latest["u2"].Outcome);
        Assert.Equal("passed", latest["u1"].Outcome); // an earlier unit's gate is not touched
        Assert.Contains(b.H.Rows(LedgerKinds.Verify), e => e.Stage == "unit_regate" && e.TaskId == "T-002" && e.Outcome == "failed");
        Assert.DoesNotContain(b.H.Rows(LedgerKinds.Verify), e => e.Stage == "unit_regate" && e.TaskId == "T-001");
    }

    [Fact]
    public async Task A_later_unit_that_does_not_depend_on_the_dropped_one_still_passes()
    {
        var b = await BuildAsync("test -f src/Fares.Api/second.txt");
        using var _ = b.H;
        await b.H.Services.LogAsync(Run, UnitReport.Stage, LedgerKinds.UnitGate, "passed", UnitReport.Payload(Unit("u2", 2, Api), [Plan1(b.H, "T-002")]));
        var r = await Drop(b, "u1");
        Assert.Equal("passed", Assert.Single(r.Regated).Outcome);
    }

    private static PlannedTask Plan1(TeamHarness h, string id) =>
        h.Services.LoadValidatedPlan(Run).Plan.Tasks.Single(t => t.Id.Value == id);

    [Fact]
    public async Task The_pr_body_shows_the_unit_as_dropped_in_a_dry_run_and_keeps_the_rest_of_the_body()
    {
        var b = await BuildAsync("test -f src/Fares.Api/second.txt");
        using var _ = b.H;
        var change = b.H.Services.LoadHandover(Run);
        await b.H.Services.LogAsync(Run, UnitReport.Stage, LedgerKinds.UnitGate, "passed", UnitReport.Payload(Unit("u1", 1, Db), [Plan1(b.H, "T-001")]));
        await b.H.Services.LogAsync(Run, UnitReport.Stage, LedgerKinds.UnitGate, "passed", UnitReport.Payload(Unit("u2", 2, Api), [Plan1(b.H, "T-002")]));
        var body = "Summary line\n\n" + await UnitReport.SectionAsync(b.H.Services.Ledger, Run, change, default) + "\n### Tasks\n- T-001\n";
        await b.H.Services.PullRequests.EnsurePullRequestAsync(b.Branch, "main", UnitReport.Title(change, 2), body, default);

        var r = await Drop(b, "u1");

        Assert.True(r.PrUpdated);
        Assert.False(r.Pushed);
        var text = await File.ReadAllTextAsync(Path.Combine(b.H.StateDir, "runs", Run, $"factory_{Run}_integration.pr.md"));
        Assert.Contains("| u1 | - | - | dropped |", text);
        Assert.Contains("| u2 | - | 1 verify checks over 1 task | passed |", text);
        Assert.Contains("Summary line", text);
        Assert.Contains("### Tasks\n- T-001", text);
        Assert.Equal(1, text.Split("### Units (").Length - 1);
    }

    [Fact]
    public async Task A_repeated_drop_reverts_nothing_new_and_only_refreshes_the_pr()
    {
        var b = await BuildAsync("test -f src/Fares.Api/second.txt");
        using var _ = b.H;
        await Drop(b, "u1");
        var head = (await b.H.GitIn(b.Wt, "rev-parse", "HEAD")).Output;
        var again = await Drop(b, "u1");
        Assert.True(again.AlreadyDropped);
        Assert.Equal(head, (await b.H.GitIn(b.Wt, "rev-parse", "HEAD")).Output);
        Assert.Single(b.H.Rows(LedgerKinds.UnitDropped));
    }

    [Fact]
    public async Task Drop_refuses_a_unit_that_is_not_in_the_run()
    {
        var b = await BuildAsync("true");
        using var _ = b.H;
        var head = (await b.H.GitIn(b.Wt, "rev-parse", "HEAD")).Output;
        var r = await Drop(b, "nope");
        Assert.Contains("unit nope is not in run " + Run, r.Refusal);
        Assert.Contains("u1, u2", r.Refusal);
        Assert.Equal(head, (await b.H.GitIn(b.Wt, "rev-parse", "HEAD")).Output);
        Assert.Empty(b.H.Rows(LedgerKinds.UnitDropped));
    }

    [Fact]
    public async Task Drop_refuses_when_the_pr_is_already_merged()
    {
        var b = await BuildAsync("true");
        using var _ = b.H;
        var head = (await b.H.GitIn(b.Wt, "rev-parse", "HEAD")).Output;

        var onHost = await Drop(b, "u1", new MergedHost());
        Assert.Contains("already merged", onHost.Refusal);

        // No host: the base branch holds the unit's commits once the branch was merged into it.
        await b.H.GitIn(b.H.Repo, "merge", "--ff-only", b.Branch);
        var local = await Drop(b, "u2");
        Assert.Contains("already merged", local.Refusal);
        Assert.Equal(head, (await b.H.GitIn(b.Wt, "rev-parse", "HEAD")).Output);
        Assert.Empty(b.H.Rows(LedgerKinds.UnitDropped));
    }

    [Fact]
    public async Task Drop_refuses_and_leaves_the_branch_alone_when_a_revert_conflicts()
    {
        var b = await BuildAsync("true");
        using var _ = b.H;
        // a later commit of another unit rewrites the file u1 created: reverting u1's creation of it cannot apply cleanly
        await File.WriteAllTextAsync(Path.Combine(b.Wt, "src/Fares.Data/first.txt"), "changed by someone else\n");
        await b.H.GitIn(b.Wt, "commit", "-aq", "-m", $"edit\n\nfactory-run: {Run}\nfactory-unit: u2");
        var head = (await b.H.GitIn(b.Wt, "rev-parse", "HEAD")).Output;

        var r = await Drop(b, "u1");

        Assert.Contains("conflicts", r.Refusal);
        Assert.Equal(head, (await b.H.GitIn(b.Wt, "rev-parse", "HEAD")).Output);
        Assert.Equal("", (await b.H.GitIn(b.Wt, "status", "--porcelain")).Output.Trim());
        Assert.Empty(b.H.Rows(LedgerKinds.UnitDropped));
    }

    [Fact]
    public void ReplaceSection_swaps_only_the_unit_table()
    {
        var old = "head\n\n### Units (2, built in order)\n| a |\n\n### Tasks\n- T\n";
        Assert.Equal("head\n\n### Units (2, built in order)\n| b |\n\n### Tasks\n- T\n", UnitReport.ReplaceSection(old, "### Units (2, built in order)\n| b |\n"));
        Assert.EndsWith("### Units (1)\n| b |\n", UnitReport.ReplaceSection("no table here\n", "### Units (1)\n| b |\n"));
    }

    [Fact]
    public async Task A_failed_unit_ends_the_change_run_awaiting_a_human_with_the_pr_open_and_the_unit_marked()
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
        Assert.Equal("parked", result!.Status);
        Assert.Contains("awaiting human: unit u1 failed its gates", result.Detail);
        Assert.Contains($"factory-s2 unit drop {Run} u1", result.Detail);
        Assert.Equal("failed", Assert.Single(h.Rows(LedgerKinds.UnitGate)).Outcome);
        Assert.DoesNotContain(h.Rows(LedgerKinds.Run), e => e.Outcome == "failed");
        var pr = await File.ReadAllTextAsync(Path.Combine(h.StateDir, "runs", Run, $"factory_{Run}_integration.pr.md"));
        Assert.Contains("[factory] ", pr.Split('\n')[0]);
        Assert.Contains("| u1 | - | 1 verify checks over 1 task | failed: team-T-001: T-001: VerifyBudgetExhausted", pr);
        Assert.DoesNotContain("failed: team-T-001: T-001: VerifyBudgetExhausted [{ Name = \"never passes\"\n", pr);
        Assert.DoesNotContain("\n", UnitReport.OneLine("a\nb")); // the failure sits on one line
    }

    private sealed class NoHuman : IHumanChannel
    {
        public Task<MergeApprovalResponse> ApproveAsync(MergeApprovalRequest request, CancellationToken ct) => throw new InvalidOperationException("no approval expected");
    }
}
