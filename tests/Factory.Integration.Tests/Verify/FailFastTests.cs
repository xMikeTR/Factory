using Factory.Core;
using Factory.Harness;
using Factory.Harness.Sandbox;
using Factory.Integration.Tests.Support;
using Factory.S2.Git;
using Factory.S2.Verify;
using Xunit;
using static Factory.Integration.Tests.Support.Plans;

namespace Factory.Integration.Tests.Verify;

/// The red run and the stash check only ask "does it fail": each recognised check stops at its first failing test. Nothing that has to see
/// every failure does.
public sealed class FailFastTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("s2-failfast-").FullName;
    private readonly MemoryLedger _ledger = new();

    private const string Vitest = "npx vitest run --project ui-page ui-contract/tests/orders.page.test.tsx";
    private const string Playwright = "npx playwright test AC-1.spec.ts";
    private const string Dotnet = "dotnet test 'a.csproj'";

    public FailFastTests()
    {
        foreach (var args in new[] { new[] { "init", "-q" }, ["-c", "user.name=t", "-c", "user.email=t@t", "commit", "-q", "--allow-empty", "-m", "init"] })
            ProcessRunner.RunAsync("git", args, _dir, TimeSpan.FromSeconds(30)).GetAwaiter().GetResult();
    }

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private async Task<(List<string> Commands, List<VerifyOutcome> Outcomes)> RunAsync(string stage)
    {
        var sandboxes = new Sandboxes();
        var runner = new VerifyRunner(_ledger, sandboxes, new GitWorkspace(_dir, Path.Combine(_dir, ".state")));
        var outcomes = await runner.RunTaskAsync("run-1", "team-T-1", Task("T-1", Auto("contract", Vitest), Auto("flow", Playwright), Auto("unit", Dotnet), Auto("lint", "npx eslint .")), 1, _dir, default, stage);
        return (sandboxes.Commands, outcomes);
    }

    [Theory]
    [InlineData("red_run")]
    [InlineData("stash_check")]
    public async Task The_two_stashed_runs_stop_each_recognised_check_at_its_first_failure_and_still_run_every_check(string stage)
    {
        var (commands, outcomes) = await RunAsync(stage);

        Assert.Equal(["npx vitest run --bail=1 --project ui-page ui-contract/tests/orders.page.test.tsx", "npx playwright test --max-failures=1 AC-1.spec.ts", Dotnet, "npx eslint ."], commands);
        Assert.Equal(["contract", "flow", "unit", "lint"], outcomes.Select(o => o.Name));
        Assert.Contains(_ledger.Events, e => e.Stage == stage && e.Payload!.Contains("\"bailed\":[\"contract\",\"flow\"]"));
    }

    [Theory]
    [InlineData("verify")]
    [InlineData("unit_regate")]
    public async Task A_green_verify_never_stops_at_the_first_failure(string stage)
    {
        var (commands, _) = await RunAsync(stage);

        Assert.Equal([Vitest, Playwright, Dotnet, "npx eslint ."], commands);
        Assert.DoesNotContain(_ledger.Events, e => e.Payload is not null && e.Payload.Contains("bailed\":["));
    }

    private sealed class Sandboxes : ISandboxFactory
    {
        public List<string> Commands { get; } = [];

        public System.Threading.Tasks.Task<ICommandSandbox> ForTeamAsync(string teamId, string worktree, CancellationToken ct) => System.Threading.Tasks.Task.FromResult<ICommandSandbox>(new Fake(this));

        private sealed class Fake(Sandboxes owner) : ICommandSandbox
        {
            public string Kind => "local";
            public System.Threading.Tasks.Task<ProcessResult> RunAsync(string command, string workdir, TimeSpan timeout, IReadOnlyDictionary<string, string> env, CancellationToken ct)
            {
                owner.Commands.Add(command);
                return System.Threading.Tasks.Task.FromResult(new ProcessResult(1, "1 failed", TimeSpan.Zero, false));
            }
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }
}
