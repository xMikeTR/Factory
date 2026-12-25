using System.Text.Json;
using Factory.Core;
using Factory.Harness;
using Factory.Integration.Tests.Support;
using Factory.S2;
using Microsoft.Extensions.AI;
using Microsoft.FSharp.Collections;
using Microsoft.FSharp.Core;
using Xunit;
using static Factory.Integration.Tests.Support.ScriptedChatClient;
using static Factory.Integration.Tests.Support.TaskAwareModel;

namespace Factory.Integration.Tests.Workflow;

/// Two teams of one wave whose branches change the same file: the second to merge into integration conflicts. The run parks with the
/// two branches and the file named, integration is left clean, and after a person merges the branch by hand the same run id goes on.
public class MergeConflictWaveTests
{
    private const string Run = TeamHarness.RunId;
    private const string Db = "Fares Platform/Bookings DB";
    private const string Api = "Fares Platform/Fares API";
    private const string One = "src/Fares.Data/one.txt";
    private const string Two = "src/Fares.Api/two.txt";
    private const string Shared = "src/Fares.Data/shared.txt";

    private sealed class Human : IHumanChannel
    {
        public Task<MergeApprovalResponse> ApproveAsync(MergeApprovalRequest request, CancellationToken ct) => Task.FromResult(new MergeApprovalResponse(request.RunId, true, "t"));
    }

    private static string PlanOf(Handover h) => JsonSerializer.Serialize(new
    {
        handover = new { id = h.Id, digest = h.Digest },
        tasks = new object[]
        {
            new { id = "T-001", title = "first", instructions = "i", elements = new[] { Db }, writes = new[] { "src/Fares.Data/**" }, testWrites = new[] { "tests/Fares.Data.Tests/**" },
                  dependsOn = Array.Empty<string>(), covers = new[] { "D-0001" }, verify = new[] { new { name = "has one", kind = "invariant", run = "sh tests/Fares.Data.Tests/one.sh", timeoutSeconds = 30 } } },
            new { id = "T-002", title = "second", instructions = "i", elements = new[] { Api }, writes = new[] { "src/Fares.Api/**" }, testWrites = new[] { "tests/Fares.Api.Tests/**" },
                  dependsOn = Array.Empty<string>(), covers = Array.Empty<string>(), verify = new[] { new { name = "has two", kind = "invariant", run = "sh tests/Fares.Api.Tests/two.sh", timeoutSeconds = 30 } } },
        },
    });

    private static ChatResponse[] Works(string file, bool approached = false)
    {
        var steps = new List<ChatResponse>();
        if (!approached) steps.Add(Say("Approach: do it"));
        steps.AddRange([Call("declare_done", new { summary = "tests" }), Say("done"), Call("write_file", new { path = file, content = "// 0\n" }), Call("declare_done", new { summary = "done" }), Say("done")]);
        return [.. steps];
    }

    private sealed class Fixture : IDisposable
    {
        public TeamHarness H { get; }
        public TaskAwareModel Model { get; }
        private readonly string _handover;

        private Fixture(TeamHarness h, TaskAwareModel model, string handover) { H = h; Model = model; _handover = handover; }

        public static async Task<Fixture> CreateAsync()
        {
            var model = new TaskAwareModel();
            var h = await TeamHarness.CreateAsync(model, new Limits(8, 3), seedRepo: repo =>
            {
                Directory.CreateDirectory(Path.Combine(repo, "tests", "Fares.Api.Tests"));
                File.WriteAllText(Path.Combine(repo, "tests", "Fares.Data.Tests", "one.sh"), $"test -f {One}\n");
                File.WriteAllText(Path.Combine(repo, "tests", "Fares.Api.Tests", "two.sh"), $"test -f {Two}\n");
            });
            var path = Path.Combine(h.StateDir, "handover.json");
            Directory.CreateDirectory(h.StateDir);
            await File.WriteAllTextAsync(path, Core.Core.HandoverJson(h.Handover));
            var f = new Fixture(h, model, path);
            model.Planner(SubmitPlan(PlanOf(h.Handover)), Say("submitted"));
            return f;
        }

        /// What an out-of-scope write would leave behind: each team's branch already changed the same file.
        public async Task ClashAsync()
        {
            foreach (var (team, text) in new[] { ("team-T-001", "from the first team\n"), ("team-T-002", "from the second team\n") })
            {
                var wt = await H.Services.Git.EnsureTeamAsync(Run, team, default);
                Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(wt, Shared))!);
                await File.WriteAllTextAsync(Path.Combine(wt, Shared), text);
                await H.GitIn(wt, "add", Shared);
                await H.GitIn(wt, "commit", "-q", "-m", "wrote " + Shared);
            }
        }

        public Task<RunFinished?> RunAsync() =>
            WorkflowHost.RunAsync(S2Workflow.Build(H.Services), new StartRun(Run, _handover, ResumeArgs: ["run", "--handover", "h.json", "--run-id", Run]), new Human(), default);

        public void Dispose() => H.Dispose();
    }

    private static async Task<string> Git(Fixture f, string dir, params string[] args) => (await f.H.GitIn(dir, args)).Output;

    private static IEnumerable<string> Events(Fixture f, string outcome) =>
        f.H.Rows(LedgerKinds.TaskEvent).Where(r => r.Outcome == outcome).Select(r => r.TaskId!);

    [Fact]
    public async Task Two_teams_that_changed_the_same_file_park_the_run_naming_the_branches_and_the_file_and_leave_integration_clean()
    {
        using var f = await Fixture.CreateAsync();
        f.Model.ForTask("T-001", Works(One)).ForTask("T-002", Works(Two));
        await f.ClashAsync();

        var end = await f.RunAsync();

        Assert.True(end!.Status == "parked", end.Status + ": " + end.Detail);
        Assert.Equal(3, RunOutcome.ExitCodeOf(end.Status));
        Assert.Contains(Shared, end.Detail);
        Assert.Contains("factory/" + Run + "/team-T-00", end.Detail);
        Assert.Contains("git merge", end.Detail);
        Assert.Contains($"factory-s2 run --handover h.json --run-id {Run}", end.Detail);
        Assert.Empty(f.H.Rows(LedgerKinds.UnitGate));
        Assert.Empty(f.H.Rows(LedgerKinds.Checkpoint));
        Assert.DoesNotContain(f.H.Rows(LedgerKinds.TaskEvent), r => r.Outcome == "Failed");

        var integration = f.H.Services.Git.IntegrationPath(Run);
        Assert.Equal("", (await Git(f, integration, "status", "--porcelain")).Trim());
        Assert.False(File.Exists(Path.Combine(integration, ".git")) && (await f.H.GitIn(integration, "rev-parse", "--git-dir")).Output.Length == 0);
        var gitDir = (await Git(f, integration, "rev-parse", "--absolute-git-dir")).Trim();
        Assert.False(File.Exists(Path.Combine(gitDir, "MERGE_HEAD")));

        var rows = new List<LedgerEvent>();
        await foreach (var r in f.H.Services.Ledger.ReadAsync(Run)) rows.Add(r);
        var why = RunExplainer.Explain(rows);
        Assert.Equal("merge_conflict", why.Cause);
        Assert.Contains(Shared, why.Summary);
        Assert.Contains("git merge", why.Next.First());
    }

    [Fact]
    public async Task After_the_person_merges_the_branch_by_hand_the_same_run_goes_on_without_redoing_a_passed_task_and_if_they_do_not_it_parks_again_the_same_way()
    {
        using var f = await Fixture.CreateAsync();
        f.Model.ForTask("T-001", Works(One)).ForTask("T-002", Works(Two));
        await f.ClashAsync();
        var first = await f.RunAsync();
        Assert.Equal("parked", first!.Status);
        var calls = (f.Model.CallsFor("T-001"), f.Model.CallsFor("T-002"));

        // not resolved: the same park, not a crash and not a loop
        var again = await f.RunAsync();
        Assert.Equal("parked", again!.Status);
        Assert.Equal(first.Detail, again.Detail);
        Assert.Equal(calls, (f.Model.CallsFor("T-001"), f.Model.CallsFor("T-002")));

        // the person does what the message says
        var integration = f.H.Services.Git.IntegrationPath(Run);
        var branch = System.Text.RegularExpressions.Regex.Match(first.Detail, @"factory/" + Run + @"/team-T-00\d").Value;
        Assert.Contains($"git merge --no-ff {branch}", first.Detail);
        var merge = await ProcessRunner.RunAsync("git", ["merge", "--no-ff", "-m", "resolve", branch], integration, TimeSpan.FromSeconds(30));
        Assert.NotEqual(0, merge.ExitCode);
        await File.WriteAllTextAsync(Path.Combine(integration, Shared), "both\n");
        await f.H.GitIn(integration, "add", Shared);
        await f.H.GitIn(integration, "commit", "-q", "--no-edit");

        var done = await f.RunAsync();

        Assert.True(done!.Status == "ready_for_review", done.Status + ": " + done.Detail);
        Assert.Equal(calls, (f.Model.CallsFor("T-001"), f.Model.CallsFor("T-002"))); // nobody was asked again
        Assert.Equal(["T-001", "T-002"], Events(f, "Passed").Distinct().Order().ToArray());
        Assert.Equal("both\n", await File.ReadAllTextAsync(Path.Combine(integration, Shared)));
    }

    [Fact]
    public async Task A_merge_that_fails_for_another_reason_is_thrown_as_the_failure_it_is_and_not_labelled_a_conflict()
    {
        using var f = await Fixture.CreateAsync();
        var git = f.H.Services.Git;

        var missing = await Assert.ThrowsAsync<InvalidOperationException>(() => git.MergeTeamAsync(Run, "team-nope", default));
        Assert.IsNotType<MergeConflictException>(missing);

        var wt = await git.EnsureTeamAsync(Run, "team-T-001", default);
        var absent = await Assert.ThrowsAnyAsync<Exception>(() => git.MergeTeamIntoAsync(Run, "team-nope", wt, "team-T-001", default));
        Assert.Null(MergeConflictException.In(absent));
    }
}
