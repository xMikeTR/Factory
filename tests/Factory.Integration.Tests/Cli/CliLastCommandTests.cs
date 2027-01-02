using Factory.Core;
using Factory.Harness.Registry;
using Factory.S2;
using Factory.S2.Quality;
using Xunit;

namespace Factory.Integration.Tests.Cli;

/// ux-review, jira-mirror and close run through the command table in process, and their extracted steps are tested one by one.
[Collection(Support.ProcessEnvCollection.Name)] // the tests set and clear process environment variables
public sealed class CliLastCommandTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("factory-cli-last-").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private static async Task<(int Exit, string Out, string Error)> RunAsync(string name, params string[] args)
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var exit = await CliHelp.Find(name)!.Run!(new CommandInput(name, args, CliOptions.ParseOptions(args), RepoMap.FromArgs(args),
            new StringReader(""), output, error, CancellationToken.None));
        return (exit, output.ToString(), error.ToString());
    }

    private static async Task<T> WithoutEnvAsync<T>(string[] names, Func<Task<T>> body)
    {
        var saved = names.Select(Environment.GetEnvironmentVariable).ToArray();
        foreach (var n in names) Environment.SetEnvironmentVariable(n, null);
        try { return await body(); }
        finally { for (var k = 0; k < names.Length; k++) Environment.SetEnvironmentVariable(names[k], saved[k]); }
    }

    private static readonly string[] JiraEnv = ["JIRA_URL", "JIRA_TOKEN", "JIRA_USER"];
    private static readonly string[] CloseEnv = ["FACTORY_GATEWAY_KEY", "FACTORY_REVIEWER_SAME_FAMILY", "FACTORY_STATE_DIR"];
    private static readonly string[] ScreenshotEnv = ["FACTORY_SCREENSHOT_CMD"];

    private sealed class StubHost(string? url) : IMergedPullRequests
    {
        public Task<string?> MergedPullRequestAsync(string head, CancellationToken ct) => Task.FromResult(url);
    }

    // ---- ux-review

    [Fact]
    public async Task Ux_review_without_a_screenshot_command_says_so()
    {
        var (exit, _, error) = await WithoutEnvAsync(ScreenshotEnv, () => RunAsync("ux-review", "--repo", _dir, "--handover", _dir));
        Assert.Equal(1, exit);
        Assert.Contains("FACTORY_SCREENSHOT_CMD is not set", error);
    }

    [Fact]
    public async Task Ux_review_needs_its_handover_option()
    {
        await WithoutEnvAsync(ScreenshotEnv, async () =>
        {
            Environment.SetEnvironmentVariable("FACTORY_SCREENSHOT_CMD", "true");
            try { await Assert.ThrowsAsync<ArgumentException>(() => RunAsync("ux-review", "--repo", _dir)); }
            finally { Environment.SetEnvironmentVariable("FACTORY_SCREENSHOT_CMD", null); }
            return 0;
        });
    }

    [Fact]
    public void The_item_judgement_is_wanted_only_with_an_item_a_registry_and_scores()
    {
        var shot = new UxShot("a", "s", "b", "p.png");
        var scored = new UxReviewResult([shot], [(shot, new UxScore(4, 4, 4, ""))], []);
        var unscored = new UxReviewResult([shot], [], []);
        Assert.True(UxReviewCommand.WantsItemJudgement(new() { ["item"] = "I-1", ["registry"] = "r" }, scored));
        Assert.False(UxReviewCommand.WantsItemJudgement(new() { ["item"] = "I-1" }, scored));
        Assert.False(UxReviewCommand.WantsItemJudgement(new() { ["registry"] = "r" }, scored));
        Assert.False(UxReviewCommand.WantsItemJudgement(new() { ["item"] = "I-1", ["registry"] = "r" }, unscored));
    }

    [Fact]
    public void The_pass_mark_defaults_to_three_and_a_half_and_the_line_names_the_verdict()
    {
        // The CLI reads and prints numbers in the current culture; pin it so the test holds on a decimal-comma machine too.
        var culture = System.Globalization.CultureInfo.CurrentCulture;
        System.Globalization.CultureInfo.CurrentCulture = System.Globalization.CultureInfo.InvariantCulture;
        try { PassMarkAndLine(); }
        finally { System.Globalization.CultureInfo.CurrentCulture = culture; }
    }

    private static void PassMarkAndLine()
    {
        Assert.Equal(3.5, UxReviewCommand.Threshold([]));
        Assert.Equal(4.25, UxReviewCommand.Threshold(new() { ["threshold"] = "4.25" }));
        Assert.Equal("item_judge I-1: 4.0 vs 3.5 (pass) at abcdef12", UxReviewCommand.JudgementLine("I-1", 4.0, 3.5, true, "abcdef123456"));
        Assert.Equal("item_judge I-1: 2.0 vs 3.5 (fail) at abc", UxReviewCommand.JudgementLine("I-1", 2.0, 3.5, false, "abc"));
    }

    // ---- jira-mirror

    [Fact]
    public async Task Jira_mirror_apply_without_jira_settings_is_refused()
    {
        var (exit, _, error) = await WithoutEnvAsync(JiraEnv, () => RunAsync("jira-mirror", "--registry", _dir, "--apply"));
        Assert.Equal(1, exit);
        Assert.Contains("--apply needs JIRA_URL and JIRA_TOKEN", error);
    }

    [Fact]
    public async Task Jira_mirror_without_a_snapshot_or_jira_settings_says_what_to_give()
    {
        var (exit, _, error) = await WithoutEnvAsync(JiraEnv, () => RunAsync("jira-mirror", "--registry", _dir));
        Assert.Equal(1, exit);
        Assert.Contains("give --snapshot jira.json", error);
    }

    [Fact]
    public async Task Jira_mirror_of_an_empty_registry_with_a_snapshot_has_nothing_to_do()
    {
        var snapshot = Path.Combine(_dir, "jira.json");
        await File.WriteAllTextAsync(snapshot, "{}");
        Directory.CreateDirectory(Path.Combine(_dir, "ledger"));
        var (exit, _, error) = await WithoutEnvAsync(JiraEnv, () => RunAsync("jira-mirror", "--registry", _dir, "--snapshot", snapshot, "--applied"));
        Assert.Equal(0, exit);
        Assert.Equal("", error);
        Assert.Equal("{}", await File.ReadAllTextAsync(Path.Combine(_dir, "ledger", "jira-mirrored.json")));
    }

    [Fact]
    public async Task The_snapshot_comes_from_the_file_else_from_rest_else_nowhere()
    {
        var file = Path.Combine(_dir, "jira.json");
        await File.WriteAllTextAsync(file, "{\"DEMO-1\":\"Done\"}");
        Assert.Equal("Done", (await JiraMirrorCommand.SnapshotAsync(new() { ["snapshot"] = file }, null))!["DEMO-1"]);
        Assert.Null(await JiraMirrorCommand.SnapshotAsync(new() { ["registry"] = _dir }, null));
        var rest = JiraRestClient.FromEnvironment(new Dictionary<string, string> { ["JIRA_URL"] = "https://x.invalid", ["JIRA_TOKEN"] = "t" });
        Assert.Empty((await JiraMirrorCommand.SnapshotAsync(new() { ["registry"] = _dir }, rest))!);
    }

    // ---- close

    [Fact]
    public async Task Close_needs_its_run_id()
    {
        await Assert.ThrowsAsync<ArgumentException>(() => RunAsync("close", "--repo", _dir));
    }

    [Fact]
    public async Task Close_of_a_run_that_never_ran_records_nothing()
    {
        var (exit, output, _) = await WithoutEnvAsync(CloseEnv, async () =>
        {
            Environment.SetEnvironmentVariable("FACTORY_STATE_DIR", Path.Combine(_dir, "state")); // never the caller's Factory state
            Environment.SetEnvironmentVariable("FACTORY_GATEWAY_KEY", "test-key"); // the services need a key to build; nothing calls a model
            Environment.SetEnvironmentVariable("FACTORY_REVIEWER_SAME_FAMILY", "allow");
            return await RunAsync("close", "--repo", _dir, "--run-id", "nope");
        });
        Assert.Equal(1, exit);
        Assert.Contains("not recorded: run nope is not waiting on a merge", output);
    }

    [Fact]
    public async Task A_merged_pull_request_shows_as_pr_url_and_an_open_one_as_nothing()
    {
        Assert.Equal("pr http://pr/1", await CloseCommand.MergedAsync(new StubHost("http://pr/1"), null, null!, "b", CancellationToken.None));
        Assert.Null(await CloseCommand.MergedAsync(new StubHost(null), null, null!, "b", CancellationToken.None));
    }

    [Fact]
    public async Task A_split_run_is_merged_only_when_every_repo_is()
    {
        var all = new RunClose.SplitMerged([new("Api", _ => Task.FromResult<string?>("pr 1")), new("Ui", _ => Task.FromResult<string?>("pr 2"))]);
        Assert.Equal("Api: pr 1; Ui: pr 2", await CloseCommand.MergedAsync(null, all, null!, "b", CancellationToken.None));
        var partly = new RunClose.SplitMerged([new("Api", _ => Task.FromResult<string?>("pr 1")), new("Ui", _ => Task.FromResult<string?>(null))]);
        Assert.Null(await CloseCommand.MergedAsync(null, partly, null!, "b", CancellationToken.None));
        Assert.Contains("Ui", partly.NotMerged());
    }
}
