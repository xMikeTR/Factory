using System.Diagnostics;
using System.Text.Json;
using Factory.Core;
using Factory.Harness;
using Factory.Integration.Tests.Support;
using Factory.S2;
using Xunit;
using static Factory.Integration.Tests.Support.ScriptedChatClient;

namespace Factory.Integration.Tests.Registry;

using Core = Factory.Core.Core;

/// G5: a change run completes the code PR (pinned), then the registry PR at S (pinned). Fake PR hosts, the real merge step.
public class PairedMergeTests
{
    private const string CodePr = "https://dev.azure.com/org/proj/_git/code/pullrequest/11";
    private const string RegPr = "https://dev.azure.com/org/proj/_git/registry/pullrequest/7";
    private static readonly string S = new('b', 40);

    /// An Azure DevOps stand-in: approval is a policy, merges are recorded in a log shared by both hosts.
    private sealed class FakeAzdo(string name, string pr, List<string> log) : IPullRequests, IApprovalComments, IPolicyApprovals, IPullRequestState
    {
        public Func<Task<string>> Head { get; set; } = () => Task.FromResult("");
        public bool PolicyOk { get; set; } = true;
        public bool Completed { get; set; }
        public string? RefuseMerge { get; set; }
        public Action? OnMerge { get; set; }
        public Task<string> EnsurePullRequestAsync(string head, string baseBranch, string title, string body, CancellationToken ct) => Task.FromResult(pr);
        public Task EnableAutoMergeAsync(string url, string headSha, CancellationToken ct) { log.Add($"{name}:auto"); return Task.CompletedTask; }
        public Task<IReadOnlyList<PrComment>> CommentsAsync(string url, CancellationToken ct) => Task.FromResult<IReadOnlyList<PrComment>>([]);
        public Task<string> HeadAsync(string url, CancellationToken ct) => Head();
        public Task<PolicyApproval> ApprovedPerPolicyAsync(string url, CancellationToken ct) =>
            Task.FromResult(new PolicyApproval(PolicyOk, false, PolicyOk ? "" : "1 required reviewer has not approved"));
        public Task<bool> IsCompletedAsync(string url, CancellationToken ct) => Task.FromResult(Completed);
        public Task MergeAsync(string url, string headSha, CancellationToken ct)
        {
            if (RefuseMerge is not null) throw new InvalidOperationException(RefuseMerge);
            log.Add($"{name}:{url}@{headSha}");
            Completed = true;
            OnMerge?.Invoke();
            return Task.CompletedTask;
        }
    }

    private static MergePolicy Policy(MergeEnforcement e) => new(e, Core.DefaultMergePolicy.AutoMergeMaxRisk, Core.DefaultMergePolicy.AutoMergeMaxChangedLines);

    private static async Task<(TeamHarness H, FakeAzdo Code, FakeAzdo Reg, List<string> Log, ScriptedChatClient Model)> StartAsync(
        MergeEnforcement? enforcement = null, Func<FactorySettings, FactorySettings>? shape = null, string suite = "true", string runId = TeamHarness.RunId)
    {
        var log = new List<string>();
        var code = new FakeAzdo("code", CodePr, log);
        var reg = new FakeAzdo("registry", RegPr, log) { Head = () => Task.FromResult(S) };
        var model = new ScriptedChatClient();
        var h = await TeamHarness.CreateAsync(model, new Limits(8, 3), suite, pullRequests: code, shapeSettings: shape,
            mergePolicy: Policy(enforcement ?? MergeEnforcement.NewTiered(Microsoft.FSharp.Collections.ListModule.Empty<string>())));
        code.Head = () => h.Services.Git.HeadAsync(h.Services.Git.IntegrationPath(runId), default);
        reg.PolicyOk = true;
        h.Services.RegistryHost = reg;
        // What the start-of-run check records for a change run.
        Directory.CreateDirectory(h.Services.Settings.Workspace.RunDir(runId));
        File.WriteAllText(RegistryApproval.RecordPath(h.Services.Settings.Workspace.RunDir(runId)),
            JsonSerializer.Serialize(new ApprovedRegistry("c1", RegPr, S, "")));
        return (h, code, reg, log, model);
    }

    private static Task<RunFinished?> RunAsync(TeamHarness h, ScriptedChatClient model, bool first, string runId = TeamHarness.RunId, CancellationToken ct = default)
    {
        if (first)
            model.Enqueue(
                SubmitPlan(Workflow.S2WorkflowTests.PlanFor(h.Handover)), Say("submitted"),
                Say("Approach: add BookingStatus.cs"),
                Call("declare_done", new { summary = "test already on main" }), Say("done"),
                Call("write_file", new { path = "src/Fares.Data/BookingStatus.cs", content = "public enum BookingStatus { Draft }\n" }),
                Call("declare_done", new { summary = "added BookingStatus" }),
                Say("done"));
        else model.Enqueue();
        return WorkflowHost.RunAsync(S2Workflow.Build(h.Services), new StartRun(runId, h.WriteHandoverJson()), new NoHuman(), ct);
    }

    private sealed class NoHuman : IHumanChannel
    {
        public Task<MergeApprovalResponse> ApproveAsync(MergeApprovalRequest request, CancellationToken ct) => throw new InvalidOperationException("a PR host approves here");
    }

    [Fact]
    public async Task Code_merges_before_registry_and_both_merges_are_pinned_with_one_merged_row()
    {
        var (h, code, _, log, model) = await StartAsync();
        using var _h = h;

        var result = await RunAsync(h, model, first: true);

        Assert.Equal("merged", result?.Status);
        var head = await code.Head();
        Assert.Equal([$"code:{CodePr}@{head}", $"registry:{RegPr}@{S}"], log); // code first, each at its approved commit
        var merged = Assert.Single(h.Rows(LedgerKinds.Merge), e => e.Outcome == "merged");
        using var p = JsonDocument.Parse(merged.Payload!);
        Assert.Equal(CodePr, p.RootElement.GetProperty("code").GetProperty("pr").GetString());
        Assert.Equal(head, p.RootElement.GetProperty("code").GetProperty("head").GetString());
        Assert.Equal(RegPr, p.RootElement.GetProperty("registry").GetProperty("pr").GetString());
        Assert.Equal(S, p.RootElement.GetProperty("registry").GetProperty("commit").GetString());
        Assert.Equal(head, p.RootElement.GetProperty("head").GetString()); // the existing row shape is kept
    }

    [Fact]
    public async Task A_stop_that_arrives_while_the_two_PRs_are_merged_does_not_turn_the_merged_run_into_cancelled()
    {
        const string run = "paired-stop-1";   // RunGuard is static and keyed by run id: this test has an id of its own
        var (h, code, reg, log, model) = await StartAsync(runId: run);
        using var _h = h;
        using var cts = new CancellationTokenSource();
        RunGuard.Attach(run, cts);
        try
        {
            code.OnMerge = () => RunGuard.Cancel(run, "cancelled by you (factory-s2 stop)", _ => { });   // the stop lands while the code PR completes

            var result = await RunAsync(h, model, first: true, run, cts.Token);

            Assert.Equal("merged", result?.Status);
            Assert.False(cts.IsCancellationRequested);
            Assert.Equal(2, log.Count);                                   // the code PR and the registry PR were both completed
            Assert.True(code.Completed && reg.Completed);
            Assert.DoesNotContain(h.Ledger.Events, e => e.RunId == run && RunExplainer.IsEnd(e) && e.Outcome == "cancelled");
            Assert.DoesNotContain(h.Ledger.Events, e => e.RunId == run && e.Kind == LedgerKinds.RunAborted);
        }
        finally { RunGuard.Detach(run); }
    }

    [Fact]
    public async Task A_registry_refusal_parks_and_a_rerun_completes_only_the_registry_PR()
    {
        var (h, code, reg, log, model) = await StartAsync();
        using var _h = h;
        reg.RefuseMerge = "Head branch was modified";

        var parked = await RunAsync(h, model, first: true);

        Assert.Equal("parked", parked?.Status);
        Assert.StartsWith($"registry_merge_refused {RegPr}: the host would not complete the registry PR at {S}: Head branch was modified", parked!.Detail);
        Assert.Contains($"The code PR {CodePr} is already merged", parked.Detail);
        Assert.Single(log); // the code PR merged, the registry PR did not
        Assert.DoesNotContain(h.Rows(LedgerKinds.Merge), e => e.Outcome == "merged");

        // Re-run with the same run id (what Program does): only the registry PR is completed, nothing rebuilt or re-merged.
        reg.RefuseMerge = null;
        var runDir = h.Services.Settings.Workspace.RunDir(TeamHarness.RunId);
        var recorded = RegistryApproval.Recorded(runDir)!;
        var codeMerged = await PairedMerge.CodeMergedAsync(h.Ledger, TeamHarness.RunId, default);
        Assert.NotNull(codeMerged);
        var done = await PairedMerge.FinishAsync(h.Services, TeamHarness.RunId, recorded, codeMerged!, default);

        Assert.Equal("merged", done.Status);
        Assert.Equal([$"code:{CodePr}@{codeMerged!.Head}", $"registry:{RegPr}@{S}"], log);
        Assert.Single(h.Rows(LedgerKinds.Merge), e => e.Outcome == "merged");

        // And once more: the registry PR is already completed at S, so it finishes without a second merge.
        var again = await PairedMerge.FinishAsync(h.Services, TeamHarness.RunId, recorded, codeMerged, default);
        Assert.Equal("merged", again.Status);
        Assert.Equal(2, log.Count);
    }

    [Fact]
    public async Task A_registry_PR_that_lost_its_approval_is_refused_not_merged()
    {
        var (h, _, reg, log, model) = await StartAsync();
        using var _h = h;
        reg.PolicyOk = false;

        var parked = await RunAsync(h, model, first: true);

        Assert.Equal("parked", parked?.Status);
        Assert.Contains($"registry_merge_refused {RegPr}", parked!.Detail);
        Assert.Contains("1 required reviewer has not approved", parked.Detail);
        Assert.Single(log);
    }

    [Fact]
    public async Task Drift_right_before_the_registry_merge_parks_as_checkpoint_drift_after_the_code_merged_and_resumes_registry_only()
    {
        var (h, code, reg, log, model) = await StartAsync();
        using var _h = h;
        var registry = h.Services.Settings.Workspace.RegistryPath;
        var root = Path.GetDirectoryName(registry)!;
        var origin = Path.Combine(root, "origin.git");
        var s = "";
        // The registry repo only exists from the merge step on (an earlier run folder would make the integration check look for P models in it).
        var baseHead = code.Head;
        code.Head = async () =>
        {
            if (s == "")
            {
                Git(root, "init", "-q", "--bare", origin);
                Git(root, "init", "-q", "-b", "main", registry);
                Git(registry, "config", "user.email", "t@t"); Git(registry, "config", "user.name", "t");
                Git(registry, "remote", "add", "origin", origin);
                File.WriteAllText(Path.Combine(registry, "README"), "registry");
                Git(registry, "add", "-A"); Git(registry, "commit", "-qm", "init");
                Git(registry, "push", "-q", "origin", "main");
                Git(registry, "checkout", "-q", "-b", "change/c1");
                File.WriteAllText(Path.Combine(registry, "design.txt"), "design");
                Git(registry, "add", "-A"); Git(registry, "commit", "-qm", "freeze");
                s = Git(registry, "rev-parse", "HEAD");
                var sNow = s;
                reg.Head = () => Task.FromResult(sNow);
                File.WriteAllText(RegistryApproval.RecordPath(h.Services.Settings.Workspace.RunDir(TeamHarness.RunId)),
                    JsonSerializer.Serialize(new ApprovedRegistry("c1", RegPr, s, "")));
            }
            return await baseHead();
        };
        // Someone else's design lands on registry main while the code PR is being completed.
        code.OnMerge = () =>
        {
            var other = Path.Combine(root, "other");
            Git(root, "clone", "-q", "-b", "main", origin, other);
            Git(other, "config", "user.email", "o@o"); Git(other, "config", "user.name", "o");
            File.WriteAllText(Path.Combine(other, "billing.txt"), "billing");
            Git(other, "add", "-A"); Git(other, "commit", "-qm", "Add billing design");
            Git(other, "push", "-q", "origin", "HEAD:main");
        };

        var parked = await RunAsync(h, model, first: true);

        Assert.True(Checkpoint.DriftStatus == parked?.Status, parked?.Detail);
        Assert.Single(log); // the code PR merged; the registry PR did not
        Assert.StartsWith($"the code PR {CodePr} is already merged", parked!.Detail);
        Assert.Contains("Add billing design", parked.Detail);
        Assert.Contains("approve the registry PR again", parked.Detail);
        Assert.Contains("only completes the registry PR", parked.Detail);
        Assert.DoesNotContain(h.Rows(LedgerKinds.Merge), e => e.Outcome == "merged");

        // designc brings main into the change branch and re-sends: S2 contains main, the run is re-pinned to it, and only the registry completes.
        Git(registry, "fetch", "-q", "origin", "main");
        Git(registry, "merge", "-q", "--no-edit", "origin/main");
        var s2 = Git(registry, "rev-parse", "HEAD");
        reg.Head = () => Task.FromResult(s2);
        var codeMerged = (await PairedMerge.CodeMergedAsync(h.Ledger, TeamHarness.RunId, default))!;
        var done = await PairedMerge.FinishAsync(h.Services, TeamHarness.RunId, new ApprovedRegistry("c1", RegPr, s2, ""), codeMerged with { RegistryAtMerge = null }, default); // the full check is covered below; this registry dir would make it look for P models

        Assert.Equal("merged", done.Status);
        Assert.Equal(2, log.Count);
        Assert.Equal($"registry:{RegPr}@{s2}", log[1]);
    }

    [Fact]
    public async Task A_run_that_died_after_the_host_merged_the_code_PR_recovers_the_code_merged_row_and_never_restarts()
    {
        var (h, code, _, log, _) = await StartAsync();
        using var _h = h;
        await h.Services.LogAsync(TeamHarness.RunId, "merge", LedgerKinds.Merge, outcome: "TwoApprovals",
            payload: JsonSerializer.Serialize(new { url = CodePr, tier = "TwoApprovals" }));
        Assert.Null(await PairedMerge.RecoverCodeMergedAsync(h.Services, TeamHarness.RunId, S, default)); // the host has not merged it: a normal run

        code.Completed = true;
        var head = await code.Head();
        var recovered = await PairedMerge.RecoverCodeMergedAsync(h.Services, TeamHarness.RunId, S, default);

        Assert.Equal(CodePr, recovered!.Pr);
        Assert.Equal(head, recovered.Head); // the head the host reports
        Assert.Single(h.Rows(LedgerKinds.Merge), e => e.Outcome == PairedMerge.CodeMergedOutcome);
        var done = await PairedMerge.FinishAsync(h.Services, TeamHarness.RunId, RegistryApproval.Recorded(h.Services.Settings.Workspace.RunDir(TeamHarness.RunId))!, recovered, default);
        Assert.Equal("merged", done.Status);
        Assert.Equal([$"registry:{RegPr}@{S}"], log); // only the registry PR merged
        Assert.Equal(recovered.Head, (await PairedMerge.RecoverCodeMergedAsync(h.Services, TeamHarness.RunId, S, default))!.Head); // idempotent
        Assert.Single(h.Rows(LedgerKinds.Merge), e => e.Outcome == PairedMerge.CodeMergedOutcome);
    }

    private static async Task<RunFinished> RepinnedAsync(TeamHarness h, FakeAzdo code, FakeAzdo reg)
    {
        File.Copy(h.WriteHandoverJson(), h.Services.Settings.Workspace.HandoverCopyPath(TeamHarness.RunId), overwrite: true);
        var head = await code.Head();
        await PairedMerge.RecordCodeMergedAsync(h.Services, TeamHarness.RunId, new CodeMerge(CodePr, head, ["azure devops policy"], false, S), default);
        var codeMerged = (await PairedMerge.CodeMergedAsync(h.Ledger, TeamHarness.RunId, default))!;
        var s2 = new string('c', 40);
        reg.Head = () => Task.FromResult(s2);
        return await PairedMerge.FinishAsync(h.Services, TeamHarness.RunId, new ApprovedRegistry("c1", RegPr, s2, ""), codeMerged, default);
    }

    [Fact]
    public async Task A_registry_re_pinned_after_the_code_merged_is_fully_checked_on_code_main_before_it_merges()
    {
        var (h, code, reg, log, _) = await StartAsync();
        using var _h = h;

        var done = await RepinnedAsync(h, code, reg);

        Assert.Equal("merged", done.Status);
        Assert.Equal($"registry:{RegPr}@{new string('c', 40)}", Assert.Single(log));
        Assert.Contains(h.Rows(LedgerKinds.Verify), e => e.Stage == "integration_verify");
        Assert.Single(h.Rows(LedgerKinds.Merge), e => e.Outcome == PairedMerge.CheckedOutcome);
    }

    [Fact]
    public async Task A_failing_full_check_after_the_re_pin_parks_as_checkpoint_and_the_registry_PR_is_not_merged()
    {
        var (h, code, reg, log, _) = await StartAsync(suite: "false");
        using var _h = h;

        var parked = await RepinnedAsync(h, code, reg);

        Assert.Equal(Checkpoint.Status, parked.Status);
        Assert.StartsWith($"the code PR {CodePr} is already merged (at ", parked.Detail);
        Assert.Contains($"and the registry PR {RegPr} is not. The full check of code main against the re-approved design cccccccccc failed", parked.Detail);
        Assert.Contains("Next: fix this in a follow-up change", parked.Detail);
        Assert.Empty(log);
        Assert.DoesNotContain(h.Rows(LedgerKinds.Merge), e => e.Outcome == PairedMerge.CheckedOutcome);
    }

    [Fact]
    public async Task Auto_merge_is_refused_for_a_change_run_and_nothing_is_enabled()
    {
        var (h, _, _, log, model) = await StartAsync(MergeEnforcement.Auto);
        using var _h = h;

        var parked = await RunAsync(h, model, first: true);

        Assert.Equal("parked", parked?.Status);
        Assert.StartsWith($"auto_merge_refused {CodePr}: a change run completes its code PR and its registry PR together", parked!.Detail);
        Assert.Empty(log);
    }

    private static string Git(string dir, params string[] args)
    {
        var psi = new ProcessStartInfo("git") { WorkingDirectory = dir, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var o = p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        Assert.True(p.ExitCode == 0, $"git {string.Join(' ', args)}: {p.StandardError.ReadToEnd()}");
        return o.Trim();
    }
}
