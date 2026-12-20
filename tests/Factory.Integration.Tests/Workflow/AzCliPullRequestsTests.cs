using Factory.Integration.Tests.Support;
using Factory.S2;
using Xunit;

namespace Factory.Integration.Tests.Workflow;

/// The az CLI path against a fake `az` that logs its arguments and answers like Azure DevOps would.
public class AzCliPullRequestsTests : IDisposable
{
    private const string Url = "https://dev.azure.com/org/proj/_git/repo/pullrequest/42";
    private readonly string _dir = Directory.CreateTempSubdirectory("azcli-").FullName;
    private string Log => Path.Combine(_dir, "calls.log");

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    /// `active` lists answer `existing`; `completed` lists answer `merged`; create answers the url.
    private AzCliPullRequests Az(string existing = "", string merged = "")
    {
        var script = Path.Combine(_dir, "az");
        File.WriteAllText(script, $$"""
            #!/usr/bin/env bash
            printf '%s\x1f' "$@" >> '{{Log}}'; echo >> '{{Log}}'
            case "$*" in
              *"--status active"*) echo '{{existing}}' ;;
              *"--status completed"*) echo '{{merged}}' ;;
              *"pr create"*) echo '{{Url}}' ;;
              *"pr show"*) cat '{{_dir}}/show.json' ;;
              *"pr policy list"*) cat '{{_dir}}/policies.json' ;;
              *"devops invoke"*) cp "$(printf '%s\n' "$@" | grep -A1 -- --in-file | tail -1)" '{{_dir}}/patch-body.json' ;;
            esac
            """.Replace("\r", ""));
        Scripts.MakeExecutable(script);
        WarmUp(script);
        return new AzCliPullRequests(_dir, script);
    }

    /// Another test starting a process while this script was being written can still hold it open for writing for a moment
    /// (between its fork and exec), and exec then fails with ETXTBSY. Once one exec succeeds that window has passed.
    private void WarmUp(string script)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                using var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(script) { RedirectStandardOutput = true })!;
                p.WaitForExit();
                break;
            }
            catch (System.ComponentModel.Win32Exception) when (attempt < 50) { Thread.Sleep(10); }
        }
        File.Delete(Log); // the warm-up call is not one of the test's calls
    }

    private List<string[]> Calls() => File.ReadAllLines(Log).Select(l => l.Split('\x1f', StringSplitOptions.RemoveEmptyEntries)).ToList();

    [Fact]
    public async Task Ensure_creates_a_pr_from_the_integration_branch_when_none_is_open_and_reuses_an_open_one()
    {
        Assert.Equal(Url, await Az().EnsurePullRequestAsync("factory/r1/integration", "main", "[factory] h: 2 tasks", "body", default));
        var create = Calls()[1];
        Assert.Equal(["repos", "pr", "create", "--source-branch", "factory/r1/integration", "--target-branch", "main", "--title", "[factory] h: 2 tasks", "--description", "body"],
            create.Take(11));

        File.Delete(Log);
        Assert.Equal(Url, await Az(existing: Url).EnsurePullRequestAsync("factory/r1/integration", "main", "t", "b", default));
        Assert.Single(Calls()); // only the list: nothing created
    }

    [Fact]
    public async Task Merged_is_the_completed_pr_from_the_branch_or_null()
    {
        Assert.Null(await Az().MergedPullRequestAsync("factory/r1/integration", default));
        Assert.Equal(Url, await Az(merged: Url).MergedPullRequestAsync("factory/r1/integration", default));
        Assert.All(Calls(), c => Assert.Equal(["repos", "pr", "list", "--source-branch", "factory/r1/integration", "--status", "completed"], c.Take(7)));
    }

    [Fact]
    public async Task Auto_merge_sets_auto_complete_with_squash_on_the_pr_id()
    {
        await Az().EnableAutoMergeAsync(Url, "abc", default);
        Assert.Equal(["repos", "pr", "update", "--id", "42", "--auto-complete", "true", "--squash", "true"], Calls().Single());
    }

    private const string Show = """{"lastMergeSourceCommit": {"commitId": "abc123"}, "repository": {"id": "repo-guid", "project": {"name": "Proj"}}}""";

    [Fact]
    public async Task Head_is_the_last_merge_source_commit()
    {
        File.WriteAllText(Path.Combine(_dir, "show.json"), Show);
        Assert.Equal("abc123", await Az().HeadAsync(Url, default));
        Assert.Equal(["repos", "pr", "show", "--id", "42", "-o", "json"], Calls().Single());
    }

    [Fact]
    public async Task Approval_is_per_policy_the_exact_policy_list_command_and_a_reviewer_policy_must_exist()
    {
        var az = Az();
        File.WriteAllText(Path.Combine(_dir, "policies.json"), AzdoFixtures.Evaluations(AzdoFixtures.Evaluation(AzdoFixtures.MinimumReviewers, "approved")));
        Assert.True((await az.ApprovedPerPolicyAsync(Url, default)).Approved);
        Assert.Equal(["repos", "pr", "policy", "list", "--id", "42", "-o", "json"], Calls().Single());

        File.WriteAllText(Path.Combine(_dir, "policies.json"), AzdoFixtures.Evaluations(AzdoFixtures.Evaluation(AzdoFixtures.RequiredReviewers, "running", "Required reviewers")));
        var waiting = await az.ApprovedPerPolicyAsync(Url, default);
        Assert.False(waiting.Approved);
        Assert.False(waiting.PolicyMissing);
        Assert.Contains("Required reviewers is running", waiting.Why);

        // a passing build policy alone is not an approval
        File.WriteAllText(Path.Combine(_dir, "policies.json"), AzdoFixtures.Evaluations(AzdoFixtures.Evaluation("0609b952-1397-4640-95ec-e00a01b2c241", "approved", "Build")));
        Assert.True((await az.ApprovedPerPolicyAsync(Url, default)).PolicyMissing);

        // a non-blocking reviewer policy does not count, and a rejected blocking one blocks
        File.WriteAllText(Path.Combine(_dir, "policies.json"), AzdoFixtures.Evaluations(AzdoFixtures.Evaluation(AzdoFixtures.MinimumReviewers, "approved", blocking: false)));
        Assert.True((await az.ApprovedPerPolicyAsync(Url, default)).PolicyMissing);
        File.WriteAllText(Path.Combine(_dir, "policies.json"), AzdoFixtures.Evaluations(
            AzdoFixtures.Evaluation(AzdoFixtures.MinimumReviewers, "approved"), AzdoFixtures.Evaluation("0609b952-1397-4640-95ec-e00a01b2c241", "rejected", "Build")));
        Assert.Contains("Build is rejected", (await az.ApprovedPerPolicyAsync(Url, default)).Why);
    }

    [Fact]
    public async Task Merge_completes_with_squash_pinned_to_the_commit_through_az_devops_invoke()
    {
        File.WriteAllText(Path.Combine(_dir, "show.json"), Show);
        await Az().MergeAsync(Url, "abc123", default);
        var invoke = Calls()[1];
        Assert.Equal(["devops", "invoke", "--area", "git", "--resource", "pullRequests",
            "--route-parameters", "project=Proj", "repositoryId=repo-guid", "pullRequestId=42", "--http-method", "PATCH"], invoke.Take(12));
        Assert.Equal(["--api-version", "7.1", "--detect", "true", "-o", "none"], invoke.Skip(14));
        using var body = System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(_dir, "patch-body.json")));
        Assert.Equal("completed", body.RootElement.GetProperty("status").GetString());
        Assert.Equal("abc123", body.RootElement.GetProperty("lastMergeSourceCommit").GetProperty("commitId").GetString());
        Assert.Equal("squash", body.RootElement.GetProperty("completionOptions").GetProperty("mergeStrategy").GetString());
    }

    [Fact]
    public void A_body_over_the_azure_devops_limit_is_cut_with_a_note()
    {
        Assert.Equal("short", AzCliPullRequests.Description("short"));
        var cut = AzCliPullRequests.Description(new string('x', 10_000));
        Assert.Equal(AzCliPullRequests.MaxDescription, cut.Length);
        Assert.Contains("cut to fit Azure DevOps", cut);
    }

    [Fact]
    public void Github_and_azdo_together_are_refused()
    {
        Assert.Throws<ArgumentException>(() => CliOptions.PullRequestHost(new() { ["github"] = "", ["azdo"] = "" }, _dir));
        Assert.IsType<AzCliPullRequests>(CliOptions.PullRequestHost(new() { ["azdo"] = "" }, _dir));
        Assert.Null(CliOptions.PullRequestHost(new(), _dir));
    }
}
