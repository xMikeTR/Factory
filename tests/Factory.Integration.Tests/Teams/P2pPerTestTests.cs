using Factory.Core;
using Factory.Harness;
using Factory.Harness.Registry;
using Factory.Harness.Policy;
using Factory.S2;
using Factory.Integration.Tests.Support;
using Factory.S2.Teams;
using Xunit;
using static Factory.Integration.Tests.Support.ScriptedChatClient;

namespace Factory.Integration.Tests.Teams;

/// The per-task pass-to-pass check with a command that is already red on the baseline: judged per test where the runner prints them.
/// A stand-in `vitest` on PATH prints the JSON report from `tests/vitest-report.txt` (`status|file|name` per line) plus a failing test
/// while the task's file says BREAK, so no node is needed.
[Collection(Support.ProcessEnvCollection.Name)]
public sealed class P2pPerTestTests
{
    private static readonly IReadOnlyDictionary<string, DecisionAnswer> NoAnswers = new Dictionary<string, DecisionAnswer>();
    private const string NewFile = "src/Fares.Data/BookingStatus.cs";

    private const string FakeVitest = """
        #!/bin/sh
        out=; for a; do case $a in --outputFile=*) out=${a#--outputFile=};; esac; done
        rc=0; files=
        add() { [ "$1" = failed ] && rc=1; files="$files{\"name\":\"$PWD/$2\",\"status\":\"$1\",\"message\":\"\",\"assertionResults\":[{\"title\":\"$3\",\"fullName\":\"$3\",\"status\":\"$1\",\"failureMessages\":[\"expected 1\"]}]},"; }
        while IFS='|' read -r st f n; do [ -n "$st" ] && add "$st" "$f" "$n"; done < tests/vitest-report.txt
        grep -q BREAK src/Fares.Data/BookingStatus.cs 2>/dev/null && add failed src/b.test.ts "broken by the task"
        [ -f tests/vitest-noreport ] && out=
        if [ -n "$out" ]; then printf '{"success":%s,"testResults":[%s]}' "$([ $rc = 0 ] && echo true || echo false)" "${files%,}" > "$out"; else echo "plain run"; fi
        exit $rc
        """;

    static P2pPerTestTests()
    {
        var dir = Directory.CreateTempSubdirectory("fake-vitest-").FullName;
        var path = Path.Combine(dir, "vitest");
        File.WriteAllText(path, FakeVitest.Replace("\r\n", "\n"));
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        Environment.SetEnvironmentVariable("PATH", dir + Path.PathSeparator + Environment.GetEnvironmentVariable("PATH"));
    }

    private static PlannedTask T001() => Plans.Task("T-001", Plans.Auto("file exists", $"test -f {NewFile}"));

    private static Handover WithCommand(Handover h, string command) => h.WithTests(TestMaps.Map(
        [TestMaps.Element("Fares Platform/Bookings DB", [], [TestMaps.Named("shell", "tests/vitest-report.txt", command)])]));

    private static Action<string> Seed(bool noReport = false) => repo =>
    {
        File.WriteAllText(Path.Combine(repo, "tests", "vitest-report.txt"), "failed|src/a.test.ts|already red\npassed|src/b.test.ts|fine\n");
        if (noReport) File.WriteAllText(Path.Combine(repo, "tests", "vitest-noreport"), "");
    };

    private static ScriptedChatClient BreakThenFix() => new(
        Say("Approach: add BookingStatus.cs"),
        Call("declare_done", new { summary = "verify block already fails" }), Say("done"),
        Call("write_file", new { path = NewFile, content = "BREAK\n" }),
        Call("declare_done", new { summary = "added" }), Say("done"),
        Call("write_file", new { path = NewFile, content = "public enum BookingStatus { Draft }\n" }),
        Call("declare_done", new { summary = "fixed" }), Say("done"));

    /// One test already red on the baseline must not switch the check off: the regression next to it is caught, the old red is ignored and listed.
    [Fact]
    public async Task A_regression_is_caught_next_to_a_test_that_was_already_red_and_the_old_red_is_listed()
    {
        var model = BreakThenFix();
        using var h = await TeamHarness.CreateAsync(model, new Limits(8, 3), seedRepo: Seed());

        var result = await new TeamRunner(h.Services, WithCommand(h.Handover, "vitest run"), TeamHarness.RunId).RunAsync(TeamHarness.TeamOf(T001()), NoAnswers, default);

        Assert.Equal(TeamStatus.Passed, result.Status);
        var rows = h.Rows(LedgerKinds.Verify).Where(e => e.Stage == "p2p").ToList();
        Assert.Equal(["failed", "passed"], rows.Select(e => e.Outcome));
        Assert.Contains(model.Requests.SelectMany(r => r), m => m.Text.Contains("broken by the task"));
        Assert.DoesNotContain(model.Requests.SelectMany(r => r), m => m.Text.Contains("These tests passed before this task and fail now") && m.Text.Contains("already red"));
        Assert.Contains("already red", rows[1].Payload);
        Assert.Contains("already_red", rows[1].Payload);
        var baseline = h.Rows(LedgerKinds.Verify).Single(e => e.Stage == "p2p_baseline");
        Assert.Contains("src/a.test.ts :: already red", baseline.Payload);
    }

    /// A runner whose tests cannot be read keeps today's behaviour (a red baseline command is skipped), and the ledger says why.
    [Fact]
    public async Task A_command_whose_runner_is_not_recognised_stays_baseline_red_with_the_reason()
    {
        var model = BreakThenFix();
        using var h = await TeamHarness.CreateAsync(model, new Limits(8, 3), seedRepo: Seed());

        var result = await new TeamRunner(h.Services, WithCommand(h.Handover, "sh -c 'exit 1'"), TeamHarness.RunId).RunAsync(TeamHarness.TeamOf(T001()), NoAnswers, default);

        Assert.Equal(TeamStatus.Passed, result.Status);
        var row = h.Rows(LedgerKinds.Verify).Single(e => e.Stage == "p2p" && e.Outcome == "baseline_red");
        Assert.Contains("runner not recognised", row.Payload);
    }

    [Fact]
    public async Task A_vitest_run_that_prints_no_report_stays_baseline_red_with_the_reason()
    {
        var model = BreakThenFix();
        using var h = await TeamHarness.CreateAsync(model, new Limits(8, 3), seedRepo: Seed(noReport: true));

        var result = await new TeamRunner(h.Services, WithCommand(h.Handover, "vitest run"), TeamHarness.RunId).RunAsync(TeamHarness.TeamOf(T001()), NoAnswers, default);

        Assert.Equal(TeamStatus.Passed, result.Status);
        var row = h.Rows(LedgerKinds.Verify).Single(e => e.Stage == "p2p" && e.Outcome == "baseline_red");
        Assert.Contains("no per-test report", row.Payload);
    }
}
