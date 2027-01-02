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

using Core = Factory.Core.Core;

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
        suite() { rc=1; files="$files{\"name\":\"$PWD/$1\",\"status\":\"failed\",\"message\":\"Cannot find module\",\"assertionResults\":[]},"; }
        broken=; grep -q BREAK src/Fares.Data/BookingStatus.cs 2>/dev/null && broken=1
        while IFS='|' read -r st f n; do
          [ -z "$st" ] && continue
          [ -n "$broken" ] && [ "$n" = fine ] && st=failed
          if [ "$st" = suite ]; then suite "$f"; else add "$st" "$f" "$n"; fi
        done < tests/vitest-report.txt
        # what the task's tree adds: only where its file exists (the baseline checkout has none)
        if [ -f src/Fares.Data/BookingStatus.cs ] && [ -f tests/vitest-after.txt ]; then
          while IFS='|' read -r st f n; do [ -n "$st" ] && add "$st" "$f" "$n"; done < tests/vitest-after.txt
        fi
        [ -f tests/vitest-noreport ] && out=
        [ -f src/Fares.Data/BookingStatus.cs ] && [ -f tests/vitest-noreport-now ] && out=
        if [ -n "$out" ]; then printf '{"success":%s,"testResults":[%s]}' "$([ $rc = 0 ] && echo true || echo false)" "${files%,}" > "$out"; else echo "plain run"; fi
        exit $rc
        """;

    static P2pPerTestTests()
    {
        var dir = Directory.CreateTempSubdirectory("fake-vitest-").FullName;
        var path = Path.Combine(dir, "vitest");
        File.WriteAllText(path, FakeVitest.Replace("\r\n", "\n"));
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        Environment.SetEnvironmentVariable("PATH", dir + Path.PathSeparator + Environment.GetEnvironmentVariable("PATH"));
    }

    private static PlannedTask T001() => Plans.Task("T-001", Plans.Auto("file exists", $"test -f {NewFile}"));

    private static Handover WithCommand(Handover h, string command) => h.WithTests(TestMaps.Map(
        [TestMaps.Element("Fares Platform/Bookings DB", [], [TestMaps.Named("shell", "tests/vitest-report.txt", command)])]));

    private static Action<string> Seed(bool noReport = false, string baseline = "failed|src/a.test.ts|already red\npassed|src/b.test.ts|fine\n", string? after = null, bool noReportNow = false) => repo =>
    {
        File.WriteAllText(Path.Combine(repo, "tests", "vitest-report.txt"), baseline);
        if (noReport) File.WriteAllText(Path.Combine(repo, "tests", "vitest-noreport"), "");
        if (noReportNow) File.WriteAllText(Path.Combine(repo, "tests", "vitest-noreport-now"), "");
        if (after is not null) File.WriteAllText(Path.Combine(repo, "tests", "vitest-after.txt"), after);
    };

    private static ScriptedChatClient FixedAtOnce() => new(
        Say("Approach: add BookingStatus.cs"),
        Call("declare_done", new { summary = "verify block already fails" }), Say("done"),
        Call("write_file", new { path = NewFile, content = "public enum BookingStatus { Draft }\n" }),
        Call("declare_done", new { summary = "added" }), Say("done"));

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
        Assert.Contains(model.Requests.SelectMany(r => r), m => m.Text.Contains("src/b.test.ts :: fine"));
        Assert.DoesNotContain(model.Requests.SelectMany(r => r), m => m.Text.Contains("These tests passed before this task and fail now") && m.Text.Contains("already red"));
        Assert.Contains("already red", rows[1].Payload);
        Assert.Contains("already_red", rows[1].Payload);
        Assert.DoesNotContain("src/a.test.ts :: already red", rows[0].Payload!.Split("\"already_red\"")[0]);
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

    /// A test that did not exist on the baseline and is red now is not a regression: it did not pass before. It is listed as new red.
    [Fact]
    public async Task A_new_red_test_is_listed_and_does_not_block()
    {
        using var h = await TeamHarness.CreateAsync(FixedAtOnce(), new Limits(8, 3), seedRepo: Seed(after: "failed|src/c.test.ts|never seen\n"));

        var result = await new TeamRunner(h.Services, WithCommand(h.Handover, "vitest run"), TeamHarness.RunId).RunAsync(TeamHarness.TeamOf(T001()), NoAnswers, default);

        Assert.Equal(TeamStatus.Passed, result.Status);
        var row = Assert.Single(h.Rows(LedgerKinds.Verify), e => e.Stage == "p2p");
        Assert.Equal("passed", row.Outcome);
        Assert.Contains("new_red", row.Payload);
        Assert.Contains("src/c.test.ts :: never seen", row.Payload);
    }

    /// A suite that did not load on the baseline (another task's module was missing) and loads now with red tests: not a regression.
    [Fact]
    public async Task A_suite_that_did_not_load_on_the_baseline_and_loads_now_with_red_tests_is_not_a_regression()
    {
        using var h = await TeamHarness.CreateAsync(FixedAtOnce(), new Limits(8, 3),
            seedRepo: Seed(baseline: "suite|src/page.test.ts|\npassed|src/b.test.ts|fine\n", after: "failed|src/page.test.ts|renders\n"));

        var result = await new TeamRunner(h.Services, WithCommand(h.Handover, "vitest run"), TeamHarness.RunId).RunAsync(TeamHarness.TeamOf(T001()), NoAnswers, default);

        Assert.Equal(TeamStatus.Passed, result.Status);
        var row = Assert.Single(h.Rows(LedgerKinds.Verify), e => e.Stage == "p2p");
        Assert.Equal("passed", row.Outcome);
        Assert.Contains("src/page.test.ts :: renders", row.Payload);
    }

    /// Red now with no per-test report, on a command that was already red: nothing proves a regression, so it does not block, and the row says so.
    [Fact]
    public async Task Red_now_without_a_report_on_an_already_red_command_is_unproven_and_does_not_block()
    {
        using var h = await TeamHarness.CreateAsync(FixedAtOnce(), new Limits(8, 3), seedRepo: Seed(noReportNow: true));

        var result = await new TeamRunner(h.Services, WithCommand(h.Handover, "vitest run"), TeamHarness.RunId).RunAsync(TeamHarness.TeamOf(T001()), NoAnswers, default);

        Assert.Equal(TeamStatus.Passed, result.Status);
        var row = Assert.Single(h.Rows(LedgerKinds.Verify), e => e.Stage == "p2p");
        Assert.Equal("unproven", row.Outcome); // only unproven results: recorded as such, never as passed
        Assert.Contains("unproven", row.Payload);
        Assert.Contains("no per-test report", row.Payload);
    }

    private static UiScreen PageOf(string file) =>
        new("orders", "Page", file, new UiText("orders.json", "00", "{}"), new UiText("t.tsx", "00", ""), Core.ToList<UiText>([]), Core.ToList<Tuple<string, string>>([]),
            Microsoft.FSharp.Core.FSharpOption<string>.None, Core.ToList<UiHoldoutCase>([]), Core.ToList<string>([]),
            Microsoft.FSharp.Core.FSharpOption<string>.None, Core.ToList<UiPath>([]), Core.ToList<string>([]), Core.ToList<UiText>([]), Microsoft.FSharp.Core.FSharpOption<string>.None, Microsoft.FSharp.Core.FSharpOption<UiMachineInfo>.None, Microsoft.FSharp.Core.FSharpOption<Factory.Core.UiLayoutPlan>.None);

    /// Through the team runner with a small UI handover: the page the task writes has its generated page tests left to the page check, and the p2p row says so.
    [Fact]
    public async Task The_p2p_row_lists_the_page_tests_left_to_the_page_check_for_a_page_the_task_writes()
    {
        using var h = await TeamHarness.CreateAsync(FixedAtOnce(), new Limits(8, 3), seedRepo: Seed());
        var handover = WithCommand(h.Handover, "vitest run").WithUi(Core.ToList([PageOf(NewFile)]));

        await new TeamRunner(h.Services, handover, TeamHarness.RunId).RunAsync(TeamHarness.TeamOf(T001()), NoAnswers, default);

        var row = h.Rows(LedgerKinds.Verify).First(e => e.Stage == "p2p");
        Assert.Contains("left_to_page_check", row.Payload);
        Assert.Contains("ui-contract/tests/orders.*page.test.tsx", row.Payload);
    }
}
