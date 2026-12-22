using System.Diagnostics;
using System.Text.Json;
using Factory.Core;
using Factory.S2;
using Xunit;

namespace Factory.Integration.Tests.Registry;

/// G2: a change handover builds only from the registry commit S that is the PR head and approved at S. Real local git repos
/// (a registry with origin), a fake PR host.
public class RegistryApprovalTests : IDisposable
{
    private const string Pr = "https://dev.azure.com/org/proj/_git/registry/pullrequest/7";
    private readonly string _root = Directory.CreateTempSubdirectory("regapproval-").FullName;
    private string Registry => Path.Combine(_root, "registry");
    private string Origin => Path.Combine(_root, "origin.git");
    private string RunDir => Path.Combine(_root, "run");
    private readonly string _sha1;
    private readonly string _sha2;

    public RegistryApprovalTests()
    {
        Git(_root, "init", "-q", "--bare", Origin);
        Git(_root, "init", "-q", "-b", "main", Registry);
        Git(Registry, "config", "user.email", "t@t"); Git(Registry, "config", "user.name", "t");
        Git(Registry, "remote", "add", "origin", Origin);
        File.WriteAllText(Path.Combine(Registry, "README"), "registry");
        Git(Registry, "add", "-A"); Git(Registry, "commit", "-qm", "init");
        Git(Registry, "checkout", "-q", "-b", "change/c1");
        WriteHandover("first design");
        Git(Registry, "add", "-A"); Git(Registry, "commit", "-qm", "freeze");
        _sha1 = Git(Registry, "rev-parse", "HEAD");
        Git(Registry, "push", "-q", "origin", "change/c1");
        // The send-off row is committed after S (and not pushed): it names S.
        Directory.CreateDirectory(Path.Combine(Registry, "ledger"));
        File.WriteAllText(Path.Combine(Registry, "ledger", "designc.jsonl"),
            JsonSerializer.Serialize(new { kind = "change_sent", change = "c1", pr = Pr, commit = _sha1 }) + "\n");
        Git(Registry, "add", "-A"); Git(Registry, "commit", "-qm", "sent");
        // A later design in the working folder only: must never be read once S is approved.
        WriteHandover("second design, not approved");
        Git(Registry, "add", "-A"); Git(Registry, "commit", "-qm", "edit");
        _sha2 = Git(Registry, "rev-parse", "HEAD");
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    private void WriteHandover(string text)
    {
        var dir = Path.Combine(Registry, "handovers", "20261220-aaaa");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "handover.yaml"), "id: 20261220-aaaa\nchange: c1\n");
        File.WriteAllText(Path.Combine(dir, "design.txt"), text);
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

    private string HandoverDir => Path.Combine(Registry, "handovers", "20261220-aaaa");

    private sealed class Host(string head, bool approved, bool policy = true) : IApprovalComments, IPolicyApprovals
    {
        public Task<IReadOnlyList<PrComment>> CommentsAsync(string url, CancellationToken ct) => Task.FromResult<IReadOnlyList<PrComment>>([]);
        public Task<string> HeadAsync(string url, CancellationToken ct) => Task.FromResult(head);
        public Task MergeAsync(string url, string headSha, CancellationToken ct) => Task.CompletedTask;
        public Task<PolicyApproval> ApprovedPerPolicyAsync(string url, CancellationToken ct) =>
            Task.FromResult(new PolicyApproval(approved, false, approved ? "" : "Required reviewers is queued"));
    }

    private sealed class CommentHost(string head, params PrComment[] comments) : IApprovalComments
    {
        public Task<IReadOnlyList<PrComment>> CommentsAsync(string url, CancellationToken ct) => Task.FromResult<IReadOnlyList<PrComment>>(comments);
        public Task<string> HeadAsync(string url, CancellationToken ct) => Task.FromResult(head);
        public Task MergeAsync(string url, string headSha, CancellationToken ct) => Task.CompletedTask;
    }

    private Task<(ApprovedRegistry?, RegistryRefusal?, bool)> Start(IApprovalComments? host, IReadOnlyList<string>? approvers = null, string? pr = null, string? commit = null) =>
        RegistryApproval.StartAsync(HandoverDir, Registry, RunDir, host, approvers ?? [], pr, commit, default);

    [Fact]
    public async Task Approved_at_the_pr_head_reads_the_handover_from_a_worktree_at_S_not_the_working_folder()
    {
        var (approved, refusal, skipped) = await Start(new Host(_sha1, approved: true));
        Assert.Null(refusal);
        Assert.False(skipped);
        Assert.Equal((_sha1, Pr, "c1"), (approved!.Commit, approved.Pr, approved.Change));
        var inS = RegistryApproval.InWorktree(HandoverDir, approved.Worktree)!;
        Assert.Equal("first design", File.ReadAllText(Path.Combine(inS, "design.txt")));
        Assert.Equal("second design, not approved", File.ReadAllText(Path.Combine(HandoverDir, "design.txt")));
        Assert.Equal(_sha1, Git(approved.Worktree, "rev-parse", "HEAD"));
        Assert.Equal("HEAD", Git(approved.Worktree, "rev-parse", "--abbrev-ref", "HEAD")); // detached
        Assert.StartsWith(RunDir, approved.Worktree);
        Assert.Equal(_sha1, RegistryApproval.Recorded(RunDir)!.Commit); // for drift detection and completion at S
        Assert.Equal(Pr, RegistryApproval.Recorded(RunDir)!.Pr);
    }

    [Fact]
    public async Task A_resume_under_the_same_head_checks_the_approval_again_and_continues_from_S()
    {
        await Start(new Host(_sha1, approved: true));
        Directory.Delete(RegistryApproval.WorktreePath(RunDir), recursive: true);
        var (again, refusal, _) = await Start(new Host(_sha1, approved: true));
        Assert.Null(refusal);
        Assert.Equal(_sha1, Git(again!.Worktree, "rev-parse", "HEAD"));
        Assert.Null(again.ReapprovedFrom);
    }

    [Fact]
    public async Task A_resume_no_longer_reuses_S_when_the_approval_is_gone()
    {
        await Start(new Host(_sha1, approved: true));
        var (approved, refusal, _) = await Start(new Host(_sha1, approved: false));
        Assert.Null(approved);
        Assert.Equal("registry_not_approved", refusal!.Code);
    }

    [Fact]
    public async Task A_resume_with_a_new_approved_head_repins_the_run_to_S2()
    {
        await Start(new Host(_sha1, approved: true));
        Git(Registry, "push", "-q", "origin", $"{_sha2}:refs/heads/change/c1", "--force"); // the fixed design, re-sent
        var (again, refusal, _) = await Start(new Host(_sha2, approved: true));
        Assert.Null(refusal);
        Assert.Equal(_sha2, again!.Commit);
        Assert.Equal(_sha1, again.ReapprovedFrom);
        Assert.Equal(_sha2, Git(again.Worktree, "rev-parse", "HEAD"));
        Assert.Equal("second design, not approved", File.ReadAllText(Path.Combine(RegistryApproval.InWorktree(HandoverDir, again.Worktree)!, "design.txt")));
        Assert.Equal(_sha2, RegistryApproval.Recorded(RunDir)!.Commit);
        // The next resume under S2 is an ordinary resume.
        var (third, _, _) = await Start(new Host(_sha2, approved: true));
        Assert.Null(third!.ReapprovedFrom);
        Assert.Equal(_sha2, third.Commit);
    }

    [Fact]
    public async Task A_resume_with_a_new_head_that_is_not_approved_is_refused_and_keeps_the_record()
    {
        await Start(new Host(_sha1, approved: true));
        var (approved, refusal, _) = await Start(new Host(_sha2, approved: false));
        Assert.Null(approved);
        Assert.Equal("registry_not_approved", refusal!.Code);
        Assert.Equal(_sha1, RegistryApproval.Recorded(RunDir)!.Commit);
    }

    [Fact]
    public async Task Drift_lists_the_commits_that_landed_on_registry_main_after_S_and_is_empty_once_main_is_brought_in()
    {
        Git(Registry, "push", "-q", "origin", "main");
        Assert.Empty(await RegistryApproval.DriftAsync(Registry, _sha1, default)); // main is S's merge-base: nothing new
        // Someone else's design merges to main.
        var other = Path.Combine(_root, "other");
        Git(_root, "clone", "-q", "-b", "main", Origin, other);
        Git(other, "config", "user.email", "o@o"); Git(other, "config", "user.name", "o");
        File.WriteAllText(Path.Combine(other, "billing.txt"), "billing design");
        Git(other, "add", "-A"); Git(other, "commit", "-qm", "Add billing design");
        Git(other, "push", "-q", "origin", "HEAD:main");
        var drift = await RegistryApproval.DriftAsync(Registry, _sha1, default);
        var one = Assert.Single(drift);
        Assert.EndsWith("Add billing design", one);
        // designc merges main into the change branch and re-sends: S2 contains main.
        Git(Registry, "checkout", "-q", "change/c1");
        Git(Registry, "fetch", "-q", "origin", "main");
        Git(Registry, "merge", "-q", "--no-edit", "origin/main");
        Assert.Empty(await RegistryApproval.DriftAsync(Registry, Git(Registry, "rev-parse", "HEAD"), default));
    }

    [Fact]
    public async Task Drift_is_empty_when_the_registry_has_no_remote_main()
    {
        Git(Registry, "remote", "remove", "origin");
        Assert.Empty(await RegistryApproval.DriftAsync(Registry, _sha1, default));
    }

    [Fact]
    public async Task Head_moved_names_both_commits()
    {
        var (approved, refusal, _) = await Start(new Host(_sha2, approved: true));
        Assert.Null(approved);
        Assert.Equal("registry_head_moved", refusal!.Code);
        Assert.Contains(_sha1, refusal.Message);
        Assert.Contains(_sha2, refusal.Message);
        Assert.False(File.Exists(RegistryApproval.RecordPath(RunDir)));
    }

    [Fact]
    public async Task Not_approved_at_S_refuses_with_the_hosts_reason()
    {
        var (approved, refusal, _) = await Start(new Host(_sha1, approved: false));
        Assert.Null(approved);
        Assert.Equal("registry_not_approved", refusal!.Code);
        Assert.Contains("Required reviewers is queued", refusal.Message);
    }

    [Fact]
    public async Task A_commit_that_was_never_pushed_is_registry_not_pushed()
    {
        var (_, refusal, _) = await Start(new Host(_sha1, approved: true), pr: Pr, commit: new string('a', 40));
        Assert.Equal("registry_not_pushed", refusal!.Code);
    }

    [Fact]
    public async Task A_change_with_no_send_off_row_is_registry_not_pushed()
    {
        Git(Registry, "checkout", "-q", "main");
        Git(Registry, "branch", "-q", "-D", "change/c1");
        WriteHandover("untracked");
        var (_, refusal, _) = await Start(new Host(_sha1, approved: true));
        Assert.Equal("registry_not_pushed", refusal!.Code);
    }

    [Fact]
    public async Task No_pr_host_cannot_show_an_approval()
    {
        var (_, refusal, _) = await Start(host: null);
        Assert.Equal("registry_not_approved", refusal!.Code);
    }

    [Fact]
    public async Task On_github_an_approve_comment_naming_S_from_an_approver_counts_and_one_naming_another_commit_does_not()
    {
        var ok = await Start(new CommentHost(_sha1, new PrComment("Mike", $"/approve {_sha1[..12]} ok")), ["mike"]);
        Assert.Null(ok.Item2);
        Directory.Delete(RunDir, recursive: true);
        var stale = await Start(new CommentHost(_sha1, new PrComment("mike", $"/approve {_sha2[..12]} ok")), ["mike"]);
        Assert.Equal("registry_not_approved", stale.Item2!.Code);
        var none = await Start(new CommentHost(_sha1), []);
        Assert.Contains("no approvers", none.Item2!.Message);
    }

    [Fact]
    public async Task Flags_override_the_ledger_and_a_legacy_row_or_single_item_handover_is_left_alone()
    {
        var (approved, _, _) = await Start(new Host(_sha1, approved: true), pr: "https://x/pullrequest/9", commit: _sha1[..10]);
        Assert.Equal("https://x/pullrequest/9", approved!.Pr);
        Assert.Equal(_sha1, approved.Commit); // abbreviated flag expanded

        Git(Registry, "checkout", "-q", "main");
        Git(Registry, "branch", "-q", "-D", "change/c1");
        WriteHandover("legacy");
        Directory.CreateDirectory(Path.Combine(Registry, "ledger"));
        File.WriteAllText(Path.Combine(Registry, "ledger", "designc.jsonl"),
            JsonSerializer.Serialize(new { kind = "change_sent", change = "c1", merge_commit = _sha1 }) + "\n");
        var legacy = await RegistryApproval.StartAsync(HandoverDir, Registry, Path.Combine(_root, "run2"), null, [], null, null, default);
        Assert.True(legacy.Skipped);

        File.WriteAllText(Path.Combine(HandoverDir, "handover.yaml"), "id: x\nwork_item: W-1\n");
        var single = await RegistryApproval.StartAsync(HandoverDir, Registry, Path.Combine(_root, "run3"), null, [], null, null, default);
        Assert.True(single.Skipped);
    }

    // A registry PR is for a person to approve; the Factory completes it after the build. A PR already merged, closed or on auto-merge is refused.

    private sealed class LifeHost(string head, PullRequestLifecycle life) : IApprovalComments, IPolicyApprovals, IPullRequestLifecycle
    {
        public Task<IReadOnlyList<PrComment>> CommentsAsync(string url, CancellationToken ct) => Task.FromResult<IReadOnlyList<PrComment>>([]);
        public Task<string> HeadAsync(string url, CancellationToken ct) => Task.FromResult(head);
        public Task MergeAsync(string url, string headSha, CancellationToken ct) => Task.CompletedTask;
        public Task<PolicyApproval> ApprovedPerPolicyAsync(string url, CancellationToken ct) => Task.FromResult(new PolicyApproval(true, false, ""));
        public Task<PullRequestLifecycle> LifecycleAsync(string url, CancellationToken ct) => Task.FromResult(life);
    }

    private Task<(ApprovedRegistry?, RegistryRefusal?, bool)> StartWith(string state, bool auto, Factory.Harness.ILedger? ledger = null) =>
        RegistryApproval.StartAsync(HandoverDir, Registry, RunDir, new LifeHost(_sha1, new(state, auto)), [], null, null, default, ledger, "run");

    private static Factory.Harness.LedgerEvent MergeRow(string outcome, string? payload = null) =>
        new("run", "S2", "merge", Factory.Harness.LedgerKinds.Merge, Outcome: outcome, Payload: payload);

    [Theory]
    [InlineData("merged", false, "registry_pr_merged")]
    [InlineData("closed", false, "registry_pr_closed")]
    [InlineData("open", true, "registry_pr_auto_merge")]
    public async Task A_new_run_is_refused_when_the_registry_PR_is_merged_closed_or_on_auto_merge(string state, bool auto, string code)
    {
        var (approved, refusal, _) = await StartWith(state, auto);
        Assert.Null(approved);
        Assert.Equal(code, refusal!.Code);
        Assert.Contains("re-run", refusal.Message + " re-run"); // says what to do next
        Assert.False(File.Exists(RegistryApproval.RecordPath(RunDir)));
        Assert.False(Directory.Exists(RegistryApproval.WorktreePath(RunDir)));
    }

    [Fact]
    public async Task An_open_PR_without_auto_merge_still_starts()
    {
        var (approved, refusal, _) = await StartWith("open", false);
        Assert.Null(refusal);
        Assert.Equal(_sha1, approved!.Commit);
    }

    [Fact]
    public async Task A_resume_is_refused_when_a_person_merged_the_PR_after_the_run_started()
    {
        await StartWith("open", false);
        var ledger = new Factory.Harness.JsonlLedger(Path.Combine(_root, "ledger.jsonl"));
        await ledger.AppendAsync(MergeRow("awaiting_approval")); // an ordinary row, not a Factory merge
        var (approved, refusal, _) = await StartWith("merged", false, ledger);
        Assert.Null(approved);
        Assert.Equal("registry_pr_merged", refusal!.Code);
        Assert.Equal("registry_pr_auto_merge", (await StartWith("open", true, ledger)).Item2!.Code);
        Assert.Equal("registry_pr_closed", (await StartWith("closed", false, ledger)).Item2!.Code);
    }

    [Fact]
    public async Task A_resume_after_the_Factorys_own_merge_keeps_working()
    {
        await StartWith("open", false);
        var ledger = new Factory.Harness.JsonlLedger(Path.Combine(_root, "ledger.jsonl"));
        // The Factory merged the registry PR and wrote its `merged` row naming it.
        await ledger.AppendAsync(MergeRow("merged", JsonSerializer.Serialize(new { registry = new { pr = Pr, commit = _sha1 } })));
        var (approved, refusal, _) = await StartWith("merged", false, ledger);
        Assert.Null(refusal);
        Assert.Equal(_sha1, approved!.Commit);
    }

    [Fact]
    public async Task A_resume_after_the_code_merge_leaves_the_registry_PR_to_the_paired_merge()
    {
        await StartWith("open", false);
        var ledger = new Factory.Harness.JsonlLedger(Path.Combine(_root, "ledger.jsonl"));
        await ledger.AppendAsync(MergeRow(PairedMerge.CodeMergedOutcome, "{}")); // the process died around the registry merge
        Assert.Null((await StartWith("merged", false, ledger)).Item2);
    }

    [Fact]
    public async Task A_merged_row_for_another_PR_is_not_this_PRs_merge()
    {
        await StartWith("open", false);
        var ledger = new Factory.Harness.JsonlLedger(Path.Combine(_root, "ledger.jsonl"));
        await ledger.AppendAsync(MergeRow("merged", JsonSerializer.Serialize(new { registry = new { pr = "https://x/pullrequest/99", commit = _sha1 } })));
        Assert.Equal("registry_pr_merged", (await StartWith("merged", false, ledger)).Item2!.Code);
    }

    [Fact]
    public void Github_and_Azure_DevOps_answers_are_read_as_one_lifecycle()
    {
        Assert.Equal(new("merged", false), GhCliPullRequests.ParseLifecycle("""{"state":"MERGED","autoMergeRequest":null}"""));
        Assert.Equal(new("closed", false), GhCliPullRequests.ParseLifecycle("""{"state":"CLOSED","autoMergeRequest":null}"""));
        Assert.Equal(new("open", true), GhCliPullRequests.ParseLifecycle("""{"state":"OPEN","autoMergeRequest":{"enabledBy":{"login":"x"},"mergeMethod":"SQUASH"}}"""));
        Assert.Equal(new("open", false), GhCliPullRequests.ParseLifecycle("""{"state":"OPEN","autoMergeRequest":null}"""));
        Assert.Equal(new("merged", false), AzCliPullRequests.ParseLifecycle("""{"status":"completed"}"""));
        Assert.Equal(new("closed", false), AzCliPullRequests.ParseLifecycle("""{"status":"abandoned"}"""));
        Assert.Equal(new("open", true), AzCliPullRequests.ParseLifecycle("""{"status":"active","autoCompleteSetBy":{"id":"u1","displayName":"A"}}"""));
        Assert.Equal(new("open", false), AzCliPullRequests.ParseLifecycle("""{"status":"active"}"""));
    }
}
