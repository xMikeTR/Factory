using Factory.Harness;
using Factory.Harness.Sandbox;
using Factory.Integration.Tests.Support;
using Factory.S2.Git;
using Factory.S2.Verify;
using Xunit;

namespace Factory.Integration.Tests.Verify;

/// A failing test is re-run alone once: pass the second time = flaky (recorded, check passes); fail again = a real failure.
public sealed class FlakeClassificationTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("flake-").FullName;
    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private const string Pass = "<testsuite><testcase classname=\"T\" name=\"A\"/><testcase classname=\"T\" name=\"B\"/></testsuite>";
    private const string Fail = "<testsuite><testcase classname=\"T\" name=\"A\"/><testcase classname=\"T\" name=\"B\"><failure/></testcase></testsuite>";

    private (VerifyRunner, MemoryLedger) Runner()
    {
        var ledger = new MemoryLedger();
        return (new VerifyRunner(ledger, new GatedSandboxFactory(new LocalSandboxFactory(), new HeavyGate(2)), new GitWorkspace(_dir, _dir)), ledger);
    }

    /// A fake suite: writes JUnit to $FACTORY_TEST_RESULTS; the first run fails test B, later runs follow `secondRun`.
    private string Suite(string secondRun, string secondExit) =>
        $"mkdir -p \"$(dirname \"$FACTORY_TEST_RESULTS\")\"; echo run >> runs.log; " +
        $"if [ \"$(wc -l < runs.log)\" -gt 1 ]; then echo '{secondRun}' > \"$FACTORY_TEST_RESULTS\"; exit {secondExit}; fi; " +
        $"echo '{Fail}' > \"$FACTORY_TEST_RESULTS\"; exit 1";

    [Fact]
    public async Task A_test_that_fails_then_passes_alone_is_flaky_and_the_check_passes()
    {
        var (runner, ledger) = Runner();

        var outcome = await runner.RunCommandAsync("r1", "integration tests", Suite(Pass, "0"), _dir, TimeSpan.FromMinutes(1), default, suite: true);

        Assert.Equal(0, outcome.ExitCode);
        var row = Assert.Single(ledger.Events, e => e.Stage == FlakeRerun.Stage);
        Assert.Contains("T.B", row.Payload);
        Assert.Contains("### Flaky tests", FlakeRerun.Section(ledger.Events)!);
        Assert.False(File.Exists(Path.Combine(_dir, VerifyRunner.ResultsPath)));
    }

    [Fact]
    public async Task A_test_that_fails_twice_stays_a_failure_and_is_not_recorded_flaky()
    {
        var (runner, ledger) = Runner();

        var outcome = await runner.RunCommandAsync("r1", "integration tests", Suite(Fail, "1"), _dir, TimeSpan.FromMinutes(1), default, suite: true);

        Assert.Equal(1, outcome.ExitCode);
        Assert.DoesNotContain(ledger.Events, e => e.Stage == FlakeRerun.Stage);
        Assert.Equal(2, File.ReadAllLines(Path.Combine(_dir, "runs.log")).Length);
    }

    [Fact]
    public async Task A_suite_that_wrote_no_results_is_not_re_run()
    {
        var (runner, ledger) = Runner();

        var outcome = await runner.RunCommandAsync("r1", "integration tests", "echo run >> runs.log; exit 1", _dir, TimeSpan.FromMinutes(1), default, suite: true);

        Assert.Equal(1, outcome.ExitCode);
        Assert.Single(File.ReadAllLines(Path.Combine(_dir, "runs.log")));
    }

    [Fact]
    public void The_re_run_is_narrowed_to_the_failing_tests_for_known_stacks()
    {
        Assert.Equal("dotnet test --filter \"FullyQualifiedName~T.B\"", FlakeRerun.Filtered("dotnet test", ["T.B"]));
        Assert.Equal("pytest -k \"b\"", FlakeRerun.Filtered("pytest", ["pkg.mod.b"]));
        Assert.Equal("npx vitest run -t \"b|c\"", FlakeRerun.Filtered("npx vitest run", ["x.b", "x.c"]));
        Assert.Null(FlakeRerun.Filtered("make test", ["x.b"]));
        Assert.Null(FlakeRerun.Filtered("dotnet test", ["x.b\"; rm -rf /"]));
    }
}
