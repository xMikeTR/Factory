using System.Diagnostics;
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

/// `factory-s2 stop`: a pause in a running workflow (scripted models, the Fares/Bookings fixture), a cancel that leaves nothing running,
/// and the request file, process record, guard and command around them.
public class RunControlTests
{
    // not TeamHarness.RunId: RunGuard is keyed by run id and is shared by every test in the process, so this class has ids of its own
    private static readonly string Run = "rc-" + Guid.NewGuid().ToString("N")[..8];
    private const string Db = "Fares Platform/Bookings DB";
    private const string One = "src/Fares.Data/one.txt";
    private const string Two = "src/Fares.Data/two.txt";

    private sealed class Human : IHumanChannel
    {
        public Task<MergeApprovalResponse> ApproveAsync(MergeApprovalRequest request, CancellationToken ct) => Task.FromResult(new MergeApprovalResponse(request.RunId, true, "t"));
    }

    /// Two tasks in ONE team (the second depends on the first and writes in the same folder), so a pause can fall between them.
    private sealed class Fixture : IDisposable
    {
        public TeamHarness H { get; }
        public TaskAwareModel Model { get; }
        public string RunDir => H.Services.Settings.Workspace.RunDir(Run);
        private readonly string _handover;

        private Fixture(TeamHarness h, TaskAwareModel model, string handover) { (H, Model, _handover) = (h, model, handover); }

        public static async Task<Fixture> CreateAsync(string? oneScript = null, IPullRequests? pullRequests = null, MergePolicy? mergePolicy = null, Func<FactorySettings, FactorySettings>? shape = null)
        {
            var model = new TaskAwareModel();
            var h = await TeamHarness.CreateAsync(model, new Limits(8, 3), pullRequests: pullRequests, mergePolicy: mergePolicy, shapeSettings: shape, seedRepo: repo =>
            {
                File.WriteAllText(Path.Combine(repo, "tests", "Fares.Data.Tests", "one.sh"), oneScript ?? $"test -f {One}\n");
                File.WriteAllText(Path.Combine(repo, "tests", "Fares.Data.Tests", "two.sh"), $"test -f {Two}\n");
            });
            var plan = JsonSerializer.Serialize(new
            {
                handover = new { id = h.Handover.Id, digest = h.Handover.Digest },
                tasks = new object[]
                {
                    new { id = "T-001", title = "first", instructions = "i", elements = new[] { Db }, writes = new[] { "src/Fares.Data/**" }, testWrites = new[] { "tests/Fares.Data.Tests/**" },
                          dependsOn = Array.Empty<string>(), covers = new[] { "D-0001" }, verify = new[] { new { name = "has one", kind = "invariant", run = "sh tests/Fares.Data.Tests/one.sh", timeoutSeconds = 60 } } },
                    new { id = "T-002", title = "second", instructions = "i", elements = new[] { Db }, writes = new[] { "src/Fares.Data/**" }, testWrites = new[] { "tests/Fares.Data.Tests/**" },
                          dependsOn = new[] { "T-001" }, covers = Array.Empty<string>(), verify = new[] { new { name = "has two", kind = "invariant", run = "sh tests/Fares.Data.Tests/two.sh", timeoutSeconds = 60 } } },
                },
            });
            Directory.CreateDirectory(h.StateDir);
            var path = Path.Combine(h.StateDir, "handover.json");
            await File.WriteAllTextAsync(path, Core.Core.HandoverJson(h.Handover));
            model.Planner(SubmitPlan(plan), Say("submitted"));
            return new Fixture(h, model, path);
        }

        public Task<RunFinished?> RunAsync(CancellationToken ct = default) =>
            WorkflowHost.RunAsync(S2Workflow.Build(H.Services), new StartRun(Run, _handover, ResumeArgs: ["run", "--handover", "h.json", "--run-id", Run]), new Human(), ct);

        public void Dispose() => H.Dispose();
    }

    private static ChatResponse[] Works(string file, Action? afterTests = null, bool approached = false)
    {
        var steps = new List<ChatResponse>();
        if (!approached) steps.Add(Say("Approach: do it"));
        steps.Add(afterTests is null ? Call("declare_done", new { summary = "tests" }) : After(Call("declare_done", new { summary = "tests" }), afterTests));
        steps.AddRange([Say("done"), Call("write_file", new { path = file, content = "// 0\n" }), Call("declare_done", new { summary = "done" }), Say("done")]);
        return [.. steps];
    }

    // ---- pause in a workflow

    [Fact]
    public async Task A_pause_asked_during_the_first_task_lets_it_finish_starts_no_second_task_and_the_resume_does_only_the_second()
    {
        using var f = await Fixture.CreateAsync();
        f.Model.ForTask("T-001", Works(One, afterTests: () => StopRequest.Write(f.RunDir, StopRequest.Pause))).ForTask("T-002", Works(Two));

        var parked = await f.RunAsync();

        Assert.Equal("parked", parked!.Status);
        Assert.Contains("paused by you, resume with", parked.Detail);
        Assert.Single(f.H.Rows(LedgerKinds.TaskEvent), r => r.TaskId == "T-001" && r.Outcome == "Passed");   // the running task finished
        Assert.Equal(0, f.Model.CallsFor("T-002"));                                                          // none was started after the request
        Assert.DoesNotContain(f.H.Rows(LedgerKinds.TaskEvent), r => r.TaskId == "T-002");
        Assert.DoesNotContain(f.H.Rows(LedgerKinds.TaskEvent), r => r.Outcome == "Failed");
        var paused = Assert.Single(f.H.Rows(LedgerKinds.RunPaused));
        Assert.Equal("paused", paused.Outcome);
        Assert.Equal("parked", f.H.Rows(LedgerKinds.Run).Single(r => r.TaskId is null).Outcome);

        var why = RunExplainer.Explain([.. f.H.Ledger.Events.Where(e => e.RunId == Run)]);
        Assert.Equal("paused", why.Cause);
        Assert.Contains("paused by you, resume with", why.Summary);

        // a new attempt starts with no request (RunControlHost clears a stale one); T-001 is not asked again
        StopRequest.Clear(f.RunDir);
        var calls = f.Model.CallsFor("T-001");
        var done = await f.RunAsync();

        Assert.True(done!.Status == "ready_for_review", done.Status + ": " + done.Detail);
        Assert.Equal(calls, f.Model.CallsFor("T-001"));
        Assert.Single(f.H.Rows(LedgerKinds.TaskEvent), r => r.TaskId == "T-001" && r.Outcome == "Passed");
        Assert.Single(f.H.Rows(LedgerKinds.TaskEvent), r => r.TaskId == "T-002" && r.Outcome == "Passed");
        Assert.Single(f.H.Rows(LedgerKinds.RunPaused));
    }

    [Fact]
    public async Task A_pause_asked_before_any_task_starts_parks_without_calling_a_model_for_any_task()
    {
        using var f = await Fixture.CreateAsync();
        f.Model.ForTask("T-001", Works(One)).ForTask("T-002", Works(Two));
        // the plan step still runs (the plan is stored first); the request is there when the first wave starts
        f.H.Ledger.OnAppend = e => { if (e.Kind == LedgerKinds.Plan) StopRequest.Write(f.RunDir, StopRequest.Pause); };

        var parked = await f.RunAsync();

        Assert.Equal("parked", parked!.Status);
        Assert.Contains("paused by you", parked.Detail);
        Assert.Equal(0, f.Model.CallsFor("T-001"));
        Assert.Equal(0, f.Model.CallsFor("T-002"));
        Assert.Single(f.H.Rows(LedgerKinds.RunPaused));

        f.H.Ledger.OnAppend = null;
        StopRequest.Clear(f.RunDir);
        var done = await f.RunAsync();
        Assert.True(done!.Status == "ready_for_review", done.Status + ": " + done.Detail);
    }

    // ---- cancel leaves nothing running

    [Fact]
    public async Task A_cancel_request_during_a_verify_command_ends_the_run_cancelled_and_leaves_no_child_process()
    {
        var marker = Path.Combine(Path.GetTempPath(), $"rc-{Guid.NewGuid():N}");
        var sleeper = "4243" + new Random().Next(10, 99);
        using var f = await Fixture.CreateAsync(oneScript: $"echo started > {marker}\nsleep {sleeper} &\nwait\n");
        f.Model.ForTask("T-001", Say("Approach: do it"), Call("declare_done", new { summary = "tests" }), Say("done")).ForTask("T-002", Works(Two));
        using var cts = new CancellationTokenSource();
        using var host = RunControlHost.Start(f.RunDir, Run, cts, poll: TimeSpan.FromMilliseconds(50), signals: false, say: _ => { });
        try
        {
            var running = Task.Run(async () => await RunOutcomeFile.RecordAsync(f.RunDir, Run, async () =>
            {
                var r = await f.RunAsync(cts.Token);
                return new RunOutcome(r!.Status, r.Detail, 0);
            }));
            var waited = Stopwatch.StartNew();
            while (!File.Exists(marker) && waited.Elapsed < TimeSpan.FromSeconds(60)) await Task.Delay(50);
            Assert.True(File.Exists(marker), "the verify command never started");
            Assert.True(Pids(sleeper).Count > 0, "the command's own child is running before the stop");
            StopRequest.Write(f.RunDir, StopRequest.Cancel);

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running);
        }
        finally { File.Delete(marker); }

        await Task.Delay(300);
        Assert.Empty(Pids(sleeper));                                                                          // the grandchild is gone too
        var result = JsonDocument.Parse(await File.ReadAllTextAsync(RunOutcomeFile.PathIn(f.RunDir))).RootElement;
        Assert.Equal("cancelled", result.GetProperty("status").GetString());
        Assert.Contains("factory-s2 stop", result.GetProperty("reason").GetString());
    }

    private static List<int> Pids(string needle)
    {
        var psi = new ProcessStartInfo("pgrep", ["-f", $"sleep {needle}"]) { RedirectStandardOutput = true, UseShellExecute = false };
        using var p = Process.Start(psi)!;
        var text = p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        return [.. text.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(int.Parse)];
    }

    // ---- merge safety

    [Fact]
    public void A_cancel_during_a_merge_is_held_until_the_merge_ends_and_a_second_cancel_forces_it()
    {
        using var cts = new CancellationTokenSource();
        RunGuard.Attach("guard-1", cts);
        var told = new List<string>();
        var merge = RunGuard.Critical("guard-1");

        Assert.False(RunGuard.Cancel("guard-1", "cancelled by you (factory-s2 stop)", told.Add));
        Assert.False(cts.IsCancellationRequested);
        Assert.True(RunGuard.IsHeld("guard-1"));
        Assert.Contains(told, t => t.Contains("merge is running"));

        merge.Dispose();                                        // the merge is whole: now the cancel happens
        Assert.True(cts.IsCancellationRequested);
        Assert.Equal("cancelled by you (factory-s2 stop)", RunGuard.ReasonOf("guard-1"));
        RunGuard.Detach("guard-1");

        using var cts2 = new CancellationTokenSource();
        RunGuard.Attach("guard-2", cts2);
        using var merge2 = RunGuard.Critical("guard-2");
        Assert.False(RunGuard.Cancel("guard-2", "first"));
        Assert.False(RunGuard.Cancel("guard-2", "the terminal was closed"));           // a second cancel of any other kind does not force it
        Assert.False(RunGuard.Cancel("guard-2", "the process was asked to stop (SIGTERM)"));
        Assert.False(cts2.IsCancellationRequested);
        Assert.True(RunGuard.Cancel("guard-2", "stopped with Ctrl+C", force: true));    // only an explicit force (Ctrl+C, second press) cuts through
        Assert.True(cts2.IsCancellationRequested);
        Assert.Equal("stopped with Ctrl+C", RunGuard.ReasonOf("guard-2"));
        RunGuard.Detach("guard-2");
    }

    [Fact]
    public void Only_the_second_Ctrl_C_forces_a_cancel_through_a_merge_and_a_stop_held_before_it_does_not_count_as_a_press()
    {
        using var cts = new CancellationTokenSource();
        RunGuard.Attach("ctrlc-1", cts);
        using var merge = RunGuard.Critical("ctrlc-1");
        Assert.False(RunGuard.Cancel("ctrlc-1", "cancelled by you (factory-s2 stop)", _ => { }));   // `stop` first: held
        var press = RunControlHost.CtrlCPress("ctrlc-1", _ => { });
        press();                                                                                     // the first Ctrl+C: still held
        Assert.False(cts.IsCancellationRequested);
        press();                                                                                     // the second: forced
        Assert.True(cts.IsCancellationRequested);
        RunGuard.Detach("ctrlc-1");
    }

    [Fact]
    public void A_cancel_held_for_a_merge_is_dropped_once_the_run_has_its_final_result()
    {
        using var cts = new CancellationTokenSource();
        var said = new List<string>();
        RunGuard.Attach("done-1", cts);
        var merge = RunGuard.Critical("done-1");
        Assert.False(RunGuard.Cancel("done-1", "cancelled by you (factory-s2 stop)"));
        RunGuard.Complete("done-1", said.Add);
        merge.Dispose();
        Assert.False(cts.IsCancellationRequested);
        Assert.Contains(said, t => t.Contains("had already finished"));
        Assert.False(RunGuard.Cancel("done-1", "stopped with Ctrl+C", force: true));    // not even a force changes a finished run
        Assert.False(cts.IsCancellationRequested);
        Assert.Null(RunGuard.ReasonOf("done-1"));
        RunGuard.Detach("done-1");
    }

    [Fact]
    public async Task A_cancel_that_lands_as_the_last_task_passes_stops_the_run_before_the_team_merge_and_leaves_integration_clean()
    {
        using var f = await Fixture.CreateAsync();
        f.Model.ForTask("T-001", Works(One)).ForTask("T-002", Works(Two));
        using var cts = new CancellationTokenSource();
        using var host = RunControlHost.Start(f.RunDir, Run, cts, poll: TimeSpan.FromMilliseconds(50), signals: false, say: _ => { });
        // the request lands as the last task passes, so the run stops before the team's merge into integration
        // (a stop that arrives during the merge is the guard test above; waiting here keeps the 50 ms poll from missing the window)
        f.H.Ledger.OnAppend = e =>
        {
            if (e.Kind != LedgerKinds.TaskEvent || e.TaskId != "T-002" || e.Outcome != "Passed") return;
            StopRequest.Write(f.RunDir, StopRequest.Cancel);
            var waited = Stopwatch.StartNew();
            while (!cts.IsCancellationRequested && waited.Elapsed < TimeSpan.FromSeconds(10)) Thread.Sleep(10);
            Assert.True(cts.IsCancellationRequested, "the watcher never applied the stop");
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => f.RunAsync(cts.Token));

        var integration = f.H.Services.Git.IntegrationPath(Run);
        Assert.Equal("", (await f.H.GitIn(integration, "status", "--porcelain")).Output.Trim());
        var mergeHead = (await f.H.GitIn(integration, "rev-parse", "--git-path", "MERGE_HEAD")).Output.Trim();
        Assert.False(File.Exists(Path.IsPathRooted(mergeHead) ? mergeHead : Path.Combine(integration, mergeHead)));            // no half-merged state
        Assert.Equal("", (await f.H.GitIn(integration, "log", "--oneline", "--grep", "factory: merge")).Output.Trim());   // the team was never merged in
    }

    /// A PR host whose "open the PR" step is where the stop arrives, and which waits until the guard has held it.
    private sealed class StopsDuringPr(string runId) : IPullRequests
    {
        public string RunDir = "";
        public Task<string> EnsurePullRequestAsync(string head, string baseBranch, string title, string body, CancellationToken ct)
        {
            StopRequest.Write(RunDir, StopRequest.Cancel);
            var waited = Stopwatch.StartNew();
            while (!RunGuard.IsHeld(runId) && waited.Elapsed < TimeSpan.FromSeconds(10)) Thread.Sleep(20);
            Assert.True(RunGuard.IsHeld(runId), "the stop was never held while the PR step ran");
            return Task.FromResult("https://github.com/o/r/pull/1");
        }
        public Task EnableAutoMergeAsync(string url, string headSha, CancellationToken ct) => Task.CompletedTask;
    }

    [Fact]
    public async Task A_stop_that_arrives_while_the_pull_request_is_opened_does_not_turn_the_finished_run_into_cancelled()
    {
        var pr = new StopsDuringPr(Run);
        using var f2 = await Fixture.CreateAsync(pullRequests: pr);
        pr.RunDir = f2.RunDir;
        f2.Model.ForTask("T-001", Works(One)).ForTask("T-002", Works(Two));
        using var cts = new CancellationTokenSource();
        using var host = RunControlHost.Start(f2.RunDir, Run, cts, poll: TimeSpan.FromMilliseconds(30), signals: false, say: _ => { });

        var code = await RunOutcomeFile.RecordAsync(f2.RunDir, Run, async () =>
        {
            var r = await f2.RunAsync(cts.Token);
            return new RunOutcome(r!.Status, r.Detail, 0);
        });

        Assert.Equal(0, code);
        Assert.False(cts.IsCancellationRequested);
        var json = JsonDocument.Parse(File.ReadAllText(RunOutcomeFile.PathIn(f2.RunDir))).RootElement;
        Assert.Equal("ready_for_review", json.GetProperty("status").GetString());                     // result.json
        var ends = f2.H.Ledger.Events.Where(e => e.RunId == Run && RunExplainer.IsEnd(e)).ToList();   // the ledger end rows
        Assert.NotEmpty(ends);
        Assert.DoesNotContain(ends, e => e.Outcome == "cancelled");
        Assert.DoesNotContain(f2.H.Ledger.Events, e => e.RunId == Run && e.Kind == LedgerKinds.RunAborted && e.Outcome == "cancelled");
    }

    private static string SecondRepo()
    {
        var dir = Directory.CreateTempSubdirectory("rc-ui-").FullName;
        File.WriteAllText(Path.Combine(dir, "README.md"), "ui\n");
        foreach (var args in new[] { new[] { "init", "-q", "-b", "main" }, ["config", "user.name", "factory-test"], ["config", "user.email", "factory-test@localhost"], ["add", "-A"], ["commit", "-q", "-m", "base"] })
        {
            var psi = new ProcessStartInfo("git") { WorkingDirectory = dir, UseShellExecute = false };
            foreach (var a in args) psi.ArgumentList.Add(a);
            using var p = Process.Start(psi)!;
            p.WaitForExit();
            Assert.Equal(0, p.ExitCode);
        }
        return dir;
    }

    [Fact]
    public async Task A_stop_that_arrives_while_a_split_run_opens_its_pull_requests_does_not_turn_the_finished_run_into_cancelled()
    {
        var pr = new StopsDuringPr(Run);
        // two named repos make the run a split run (one PR per repo); Api is the fixture repo, Ui a second small repo
        using var f2 = await Fixture.CreateAsync(pullRequests: pr, shape: st => st with { Workspace = st.Workspace with { Repos = new Dictionary<string, string> { ["Api"] = st.Workspace.RepoPath, ["Ui"] = SecondRepo() } } });
        Assert.True(f2.H.Services.IsSplit);
        pr.RunDir = f2.RunDir;
        f2.Model.ForTask("T-001", Works(One)).ForTask("T-002", Works(Two));
        using var cts = new CancellationTokenSource();
        using var host = RunControlHost.Start(f2.RunDir, Run, cts, poll: TimeSpan.FromMilliseconds(30), signals: false, say: _ => { });

        var code = await RunOutcomeFile.RecordAsync(f2.RunDir, Run, async () =>
        {
            var r = await f2.RunAsync(cts.Token);
            return new RunOutcome(r!.Status, r.Detail, 0);
        });

        Assert.Equal(0, code);
        Assert.False(cts.IsCancellationRequested);
        var json = JsonDocument.Parse(File.ReadAllText(RunOutcomeFile.PathIn(f2.RunDir))).RootElement;
        Assert.True("ready_for_review" == json.GetProperty("status").GetString(), json.ToString());
        Assert.DoesNotContain(f2.H.Ledger.Events, e => e.RunId == Run && RunExplainer.IsEnd(e) && e.Outcome == "cancelled");
    }

    [Fact]
    public async Task A_stop_held_for_the_pull_request_still_cancels_when_the_merge_step_ends_by_asking_a_person()
    {
        var tiered = new MergePolicy(MergeEnforcement.NewTiered(ListModule.Empty<string>()), Core.Core.DefaultMergePolicy.AutoMergeMaxRisk, Core.Core.DefaultMergePolicy.AutoMergeMaxChangedLines);
        using var f = await Fixture.CreateAsync(mergePolicy: tiered);       // the default host cannot merge: the step asks a person (MergeApprovalRequest)
        f.Model.ForTask("T-001", Works(One)).ForTask("T-002", Works(Two));
        using var cts = new CancellationTokenSource();
        using var host = RunControlHost.Start(f.RunDir, Run, cts, poll: TimeSpan.FromMilliseconds(30), signals: false, say: _ => { });
        f.H.Ledger.OnAppend = e => { if (e.Kind == LedgerKinds.Merge) RunGuard.Cancel(Run, "cancelled by you (factory-s2 stop)", _ => { }); };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => f.RunAsync(cts.Token));

        Assert.Equal("cancelled by you (factory-s2 stop)", RunGuard.ReasonOf(Run));
    }

    [Fact]
    public async Task A_stop_that_arrives_during_finalize_cannot_replace_the_result()
    {
        using var f = await Fixture.CreateAsync();
        f.Model.ForTask("T-001", Works(One)).ForTask("T-002", Works(Two));
        using var cts = new CancellationTokenSource();
        using var host = RunControlHost.Start(f.RunDir, Run, cts, poll: TimeSpan.FromMilliseconds(30), signals: false, say: _ => { });
        f.H.Ledger.OnAppend = e => { if (e.Kind == LedgerKinds.Run && e.TaskId is null) RunGuard.Cancel(Run, "stopped with Ctrl+C", _ => { }, force: true); };

        var r = await f.RunAsync(cts.Token);

        Assert.Equal("ready_for_review", r!.Status);
        Assert.False(cts.IsCancellationRequested);
    }

    // ---- a stop inside a real git merge

    [Fact]
    public async Task A_stop_that_lands_inside_a_real_team_merge_waits_for_the_merge_to_be_whole_then_ends_the_run_cancelled()
    {
        using var f = await Fixture.CreateAsync();
        f.Model.ForTask("T-001", Works(One)).ForTask("T-002", Works(Two));
        // Git runs no hooks here (the Factory turns them off), so the pause inside the merge is a smudge filter: git runs it while it writes the merged files into the
        // integration worktree. Armed just before the team merge, it fires once, only for a `git ... merge`, notes it, and takes two seconds.
        var dir = Directory.CreateTempSubdirectory("rc-merge-").FullName;
        var marker = Path.Combine(dir, "marker");
        var armed = Path.Combine(dir, "armed");
        var script = Path.Combine(dir, "slow.sh");
        File.WriteAllText(script, $"#!/bin/sh\nG=$(ps -o ppid= -p $PPID); if [ -f {armed} ] && ps -o args= -p $G | grep -q ' merge '; then rm -f {armed} && {{ ps -o args= -p $G > {marker}; sleep 2; }}; fi\ncat\n");
        await f.H.GitIn(f.H.Repo, "config", "filter.slow.smudge", $"sh {script}");
        File.AppendAllText(Path.Combine(f.H.Repo, ".git", "info", "attributes"), "src/Fares.Data/*.txt filter=slow\n");
        f.H.Ledger.OnAppend = e => { if (e.Kind == LedgerKinds.TaskEvent && e.TaskId == "T-002" && e.Outcome == "Passed") File.WriteAllText(armed, ""); };
        using var cts = new CancellationTokenSource();
        using var host = RunControlHost.Start(f.RunDir, Run, cts, poll: TimeSpan.FromMilliseconds(30), signals: false, say: _ => { });
        try
        {
            var running = Task.Run(async () => await RunOutcomeFile.RecordAsync(f.RunDir, Run, async () =>
            {
                var r = await f.RunAsync(cts.Token);
                return new RunOutcome(r!.Status, r.Detail, 0);
            }));
            var waited = Stopwatch.StartNew();
            while (!File.Exists(marker) && waited.Elapsed < TimeSpan.FromSeconds(90)) await Task.Delay(20);
            Assert.True(File.Exists(marker), "the merge never reached the slow filter");
            StopRequest.Write(f.RunDir, StopRequest.Cancel);                                           // the stop lands while git is mid-merge
            var held = Stopwatch.StartNew();
            while (!RunGuard.IsHeld(Run) && held.Elapsed < TimeSpan.FromSeconds(1)) await Task.Delay(10);
            Assert.True(RunGuard.IsHeld(Run), "the stop was not held for the merge");
            Assert.False(cts.IsCancellationRequested);

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running);
        }
        finally { f.H.Ledger.OnAppend = null; }
        Assert.Contains(" merge ", File.ReadAllText(marker));                                          // the pause really was inside a git merge

        var integration = f.H.Services.Git.IntegrationPath(Run);
        var log = (await f.H.GitIn(integration, "log", "--merges", "--format=%s")).Output;
        Assert.Contains("factory: merge", log);                                                        // the merge commit is there: it finished
        var mergeHead = (await f.H.GitIn(integration, "rev-parse", "--git-path", "MERGE_HEAD")).Output.Trim();
        Assert.False(File.Exists(Path.IsPathRooted(mergeHead) ? mergeHead : Path.Combine(integration, mergeHead)));
        Assert.Equal("", (await f.H.GitIn(integration, "status", "--porcelain")).Output.Trim());
        Assert.Equal("cancelled", JsonDocument.Parse(File.ReadAllText(RunOutcomeFile.PathIn(f.RunDir))).RootElement.GetProperty("status").GetString());
    }

    // ---- the request file, the process record, the command

    [Fact]
    public void A_pause_request_never_replaces_a_cancel_and_clear_removes_it()
    {
        var dir = Directory.CreateTempSubdirectory("rc-").FullName;
        Assert.Null(StopRequest.Read(dir));
        StopRequest.Write(dir, StopRequest.Pause);
        Assert.True(StopRequest.PauseRequested(dir));
        StopRequest.Write(dir, StopRequest.Cancel);
        Assert.Equal(StopRequest.Cancel, StopRequest.Read(dir));
        StopRequest.Write(dir, StopRequest.Pause);
        Assert.Equal(StopRequest.Cancel, StopRequest.Read(dir));
        var json = JsonDocument.Parse(File.ReadAllText(StopRequest.PathIn(dir))).RootElement;
        Assert.Equal("cancel", json.GetProperty("action").GetString());
        Assert.Equal("factory-s2 stop", json.GetProperty("by").GetString());
        StopRequest.Clear(dir);
        Assert.Null(StopRequest.Read(dir));
    }

    [Fact]
    public void A_process_record_tells_alive_from_gone_from_a_reused_pid_and_other_machines_are_unknown()
    {
        var dir = Directory.CreateTempSubdirectory("rc-").FullName;
        Assert.Equal(RunPresence.Unknown, RunProcessRecord.Check(dir));                            // no lock, no record: no evidence
        RunProcessRecord.Write(dir);
        var me = Process.GetCurrentProcess();
        Assert.Equal(RunPresence.Alive, RunProcessRecord.Check(dir, _ => me.StartTime.ToUniversalTime()));
        Assert.Equal(RunPresence.Gone, RunProcessRecord.Check(dir, _ => null));                    // no such pid
        Assert.Equal(RunPresence.Gone, RunProcessRecord.Check(dir, _ => me.StartTime.ToUniversalTime().AddMinutes(5)));   // same pid, another process
        File.WriteAllText(RunProcessRecord.PathIn(dir), $$"""{"pid": 1, "started": "{{DateTimeOffset.UtcNow:O}}", "host": "some-other-machine"}""");
        Assert.Equal(RunPresence.Unknown, RunProcessRecord.Check(dir, _ => null));
    }

    [Fact]
    public void A_run_that_holds_its_lock_is_alive_even_without_a_record()
    {
        var dir = Directory.CreateTempSubdirectory("rc-").FullName;
        using (Factory.S2.Git.RunLiveness.Hold(dir))
            Assert.Equal(RunPresence.Alive, RunProcessRecord.Check(dir, _ => null));
        Assert.Equal(RunPresence.Gone, RunProcessRecord.Check(dir, _ => null));                    // a lock file nobody holds: the run is over
    }

    private static async Task<(string Repo, string StateDir)> StartedRunAsync(string id, bool ended = false)
    {
        var repo = Directory.CreateTempSubdirectory("stop-").FullName;
        var state = Path.Combine(repo, ".factory");
        var ledger = new JsonlLedger(Path.Combine(state, "ledger.jsonl"));
        await ledger.AppendAsync(new LedgerEvent(id, "S2", "host", LedgerKinds.RunStarted, Outcome: "started"));
        if (ended) await ledger.AppendAsync(new LedgerEvent(id, "S2", "host", LedgerKinds.RunAborted, Outcome: "failed", Payload: """{"status":"failed","detail":"x"}"""));
        return (repo, state);
    }

    private static async Task<(int Code, string Out, string Err)> StopAsync(string repo, Func<string, RunPresence> presence, params string[] args)
    {
        var o = new StringWriter(); var e = new StringWriter();
        var opts = new Dictionary<string, string> { ["repo"] = repo };
        var code = await StopCommand.RunAsync(args, opts, o, e, default, presence);
        return (code, o.ToString().Trim(), e.ToString().Trim());
    }

    [Fact]
    public async Task Stop_on_a_live_run_writes_the_request_and_says_what_will_happen()
    {
        var (repo, state) = await StartedRunAsync("bookings-1");
        var pause = await StopAsync(repo, _ => RunPresence.Alive, "bookings-1", "--pause");
        Assert.Equal(0, pause.Code);
        Assert.Equal("Asked run bookings-1 to pause. It will stop after the current task.", pause.Out);
        Assert.Equal(StopRequest.Pause, StopRequest.Read(Path.Combine(state, "runs", "bookings-1")));

        var cancel = await StopAsync(repo, _ => RunPresence.Alive, "--pause", "bookings-1");   // the flag may come first
        Assert.Equal(0, cancel.Code);
        var plain = await StopAsync(repo, _ => RunPresence.Alive, "bookings-1");
        Assert.StartsWith("Asked run bookings-1 to cancel. It will stop now", plain.Out);
        Assert.Equal(StopRequest.Cancel, StopRequest.Read(Path.Combine(state, "runs", "bookings-1")));
    }

    [Fact]
    public async Task Stop_on_a_run_whose_process_is_gone_records_it_as_cancelled_and_never_touches_a_process()
    {
        var (repo, state) = await StartedRunAsync("bookings-2");
        var r = await StopAsync(repo, _ => RunPresence.Gone, "bookings-2");
        Assert.Equal(0, r.Code);
        Assert.Equal("Run bookings-2 is not running any more. Recorded it as cancelled.", r.Out);
        var rows = new List<LedgerEvent>();
        await foreach (var e in new JsonlLedger(Path.Combine(state, "ledger.jsonl")).ReadAsync("bookings-2")) rows.Add(e);
        var end = Assert.Single(rows, RunExplainer.IsEnd);
        Assert.Equal("cancelled", end.Outcome);
        Assert.Equal("cancelled", JsonDocument.Parse(File.ReadAllText(Path.Combine(state, "runs", "bookings-2", "result.json"))).RootElement.GetProperty("status").GetString());
        Assert.Null(StopRequest.Read(Path.Combine(state, "runs", "bookings-2")));                  // no request was left for nobody

        var again = await StopAsync(repo, _ => RunPresence.Gone, "bookings-2");                     // a second stop finds it ended
        Assert.Equal("Run bookings-2 already ended (cancelled). Nothing to stop.", again.Out);
    }

    [Fact]
    public async Task Stop_that_cannot_tell_says_so_and_changes_nothing_and_unknown_or_ended_runs_are_named()
    {
        var (repo, state) = await StartedRunAsync("bookings-3");
        var r = await StopAsync(repo, _ => RunPresence.Unknown, "bookings-3");
        Assert.Equal(1, r.Code);
        Assert.Contains("Cannot tell whether run bookings-3 is still running", r.Err);
        Assert.False(File.Exists(StopRequest.PathIn(Path.Combine(state, "runs", "bookings-3"))));
        Assert.False(File.Exists(Path.Combine(state, "runs", "bookings-3", "result.json")));

        var none = await StopAsync(repo, _ => RunPresence.Alive, "nope");
        Assert.Equal(1, none.Code);
        Assert.Contains("No run with id nope", none.Err);

        var (repo2, _) = await StartedRunAsync("bookings-4", ended: true);
        var ended = await StopAsync(repo2, _ => RunPresence.Alive, "bookings-4");
        Assert.Equal(0, ended.Code);
        Assert.Equal("Run bookings-4 already ended (failed). Nothing to stop.", ended.Out);

        Assert.Equal(2, (await StopAsync(repo, _ => RunPresence.Alive)).Code);                      // no run id
    }

    [Fact]
    public async Task A_cancel_while_planning_with_nothing_saved_ends_the_run_cancelled()
    {
        using var f = await Fixture.CreateAsync();
        using var cts = new CancellationTokenSource();
        f.Model.Planner(); // the planner script (plan, then done) is already queued; a cancel lands before the first model call finishes
        cts.Cancel();
        var code = RunOutcomeFile.RecordAsync(f.RunDir, Run, async () =>
        {
            var r = await f.RunAsync(cts.Token);
            return new RunOutcome(r!.Status, r.Detail, 0);
        });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => code);
        Assert.Equal("cancelled", JsonDocument.Parse(File.ReadAllText(RunOutcomeFile.PathIn(f.RunDir))).RootElement.GetProperty("status").GetString());
        Assert.False(File.Exists(f.H.Services.Settings.Workspace.PlanPath(Run)));
    }
}
