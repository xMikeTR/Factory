using Factory.Core;
using Factory.S2;
using Xunit;

namespace Factory.Integration.Tests.Cli;

/// The middle commands run through the command table in process, with a CommandInput, the way Program.cs calls them.
public sealed class CliMiddleCommandTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("factory-cli-middle-").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private static string RepoRoot()
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d is not null && !File.Exists(Path.Combine(d.FullName, "src", "Factory.S2", "Program.cs"))) d = d.Parent;
        return d?.FullName ?? throw new InvalidOperationException("repo root not found above the test output");
    }

    private static async Task<(int Exit, string Out, string Error)> RunAsync(string name, params string[] args)
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var exit = await CliHelp.Find(name)!.Run!(new CommandInput(name, args, CliOptions.ParseOptions(args), RepoMap.FromArgs(args),
            new StringReader(""), output, error, CancellationToken.None));
        return (exit, output.ToString(), error.ToString());
    }

    [Fact]
    public async Task Digest_of_an_empty_registry_is_clean()
    {
        var (exit, output, error) = await RunAsync("digest", "--registry", _dir);
        Assert.Equal(0, exit);
        Assert.NotEmpty(output);
        Assert.Equal("", error);
    }

    [Fact]
    public async Task Budget_without_limits_says_so()
    {
        var (exit, output, _) = await RunAsync("budget", "--repo", _dir);
        Assert.Equal(0, exit);
        Assert.Contains("no item has a budget limit", output);
    }

    [Fact]
    public async Task Budget_import_with_nothing_to_import_is_rejected()
    {
        var e = await Assert.ThrowsAsync<FactoryRejectedException>(() => RunAsync("budget-import", "--repo", _dir));
        Assert.Contains("nothing to import", e.Message);
    }

    [Fact]
    public async Task Router_stats_of_an_empty_repo_prints_a_report()
    {
        var (exit, _, _) = await RunAsync("router-stats", "--repo", _dir);
        Assert.Equal(0, exit);
    }

    [Fact]
    public async Task Verify_and_ci_report_refuse_a_run_with_no_plan()
    {
        var (verifyExit, _, verifyError) = await RunAsync("verify", "--repo", _dir, "--run-id", "nope", "--check", "T-001: x", "--by", "me");
        Assert.Equal(1, verifyExit);
        Assert.Contains("no run nope with a plan", verifyError);
        var (ciExit, _, ciError) = await RunAsync("ci-report", "--repo", _dir, "--run-id", "nope", "--check", "build", "--log", "-");
        Assert.Equal(1, ciExit);
        Assert.Contains("no run nope with a plan", ciError);
    }

    [Fact]
    public async Task Rerun_of_a_task_that_is_not_in_the_plan_is_a_usage_error()
    {
        var example = Path.Combine(RepoRoot(), "examples", "fares-v3");
        var e = await Assert.ThrowsAsync<ArgumentException>(() => RunAsync("rerun", "--repo", _dir,
            "--handover", Path.Combine(example, "handover.json"), "--plan", Path.Combine(example, "plan.json"), "--task", "T-999"));
        Assert.Contains("T-999", e.Message);
    }

    [Fact]
    public async Task Repro_parity_preview_and_replay_need_their_options()
    {
        await Assert.ThrowsAsync<ArgumentException>(() => RunAsync("repro"));
        await Assert.ThrowsAsync<ArgumentException>(() => RunAsync("parity", "--designc", _dir));
        await Assert.ThrowsAsync<ArgumentException>(() => RunAsync("preview", "--designc", _dir));
        await Assert.ThrowsAsync<ArgumentException>(() => RunAsync("replay"));
        await Assert.ThrowsAsync<ArgumentException>(() => RunAsync("qa"));
        await Assert.ThrowsAsync<ArgumentException>(() => RunAsync("mutation-full"));
    }
}
