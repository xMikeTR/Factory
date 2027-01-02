using System.Text.Json;
using System.Text.Json.Nodes;
using Factory.Core;
using Factory.Harness;
using Factory.Harness.Sandbox;
using Factory.Integration.Tests.Support;
using Factory.S2;
using Factory.S2.Verify;
using Xunit;
using static Factory.Integration.Tests.Support.ScriptedChatClient;

namespace Factory.Integration.Tests.Verify;

using Core = Factory.Core.Core;

/// The integration check through its one entry point, `FullCheck.RunAsync`: every check's outcome comes back (failures included),
/// and the acceptance and token-lint checks map what they find to the tasks that own it. Local sandbox, no live model.
public sealed class FullCheckTests : IDisposable
{
    private const string Run = TeamHarness.RunId;
    private const string Api = "Fares Platform/Fares API";
    private const string Spec = "tests/acceptance/fares-api/AC-1.spec.ts";
    private const string Stray = "tests/e2e/other.spec.ts";
    private readonly List<TeamHarness> _harnesses = [];
    public void Dispose() { foreach (var h in _harnesses) h.Dispose(); }

    private const string GoodTokens = """{"font":{"size":{"body":{"$type":"dimension","$value":"16px"}}}}""";

    /// A Playwright report with one failing spec (for the element's acceptance criterion) and one passing one.
    private const string FailingReport = """
        {"suites":[{"file":"fares-api/AC-1.spec.ts","specs":[{"title":"quotes","file":"fares-api/AC-1.spec.ts","ok":false,"tests":[{"status":"unexpected"}]}]},
                   {"file":"tests/e2e/other.spec.ts","specs":[{"title":"other","file":"tests/e2e/other.spec.ts","ok":false,"tests":[{"status":"unexpected"}]}]}]}
        """;
    private const string PassingReport = """
        {"suites":[{"file":"fares-api/AC-1.spec.ts","specs":[{"title":"quotes","file":"fares-api/AC-1.spec.ts","ok":true,"tests":[{"status":"expected"}]}]}]}
        """;

    private static string ReportCommand(string json) =>
        $"mkdir -p .factory-results; cat > .factory-results/acceptance.json <<'EOF'\n{json}\nEOF\ntest \"{(json == PassingReport ? "ok" : "bad")}\" = ok";

    private static string LintCommand(string reportJson, int exit = 0) =>
        $"ROOT=$(pwd -W 2>/dev/null || pwd); mkdir -p .factory-results; cat > \"$FACTORY_LINT_REPORT\" <<EOF\n{reportJson}\nEOF\nexit {exit}";

    private static readonly string[] DbEl = ["Fares Platform/Bookings DB"], DbWrites = ["src/Fares.Data/**"], DbTests = ["tests/Fares.Data.Tests/**"], D1 = ["D-0001"];
    private static readonly string[] ApiEl = [Api], ApiWrites = ["src/Fares.Api/**"], ApiTests = ["tests/Fares.Api.Tests/**"];

    private static string Plan(Handover h) => JsonSerializer.Serialize(new
    {
        handover = new { id = h.Id, digest = h.Digest },
        tasks = new object[]
        {
            new { id = "T-000", title = "db", instructions = "i", elements = DbEl, writes = DbWrites, testWrites = DbTests,
                  dependsOn = Array.Empty<string>(), covers = D1, verify = new[] { new { name = "db", kind = "invariant", run = "sh tests/Fares.Data.Tests/x.sh", timeoutSeconds = 30 } } },
            new { id = "T-001", title = "api", instructions = "i", elements = ApiEl, writes = ApiWrites, testWrites = ApiTests,
                  dependsOn = Array.Empty<string>(), covers = Array.Empty<string>(), verify = new[] { new { name = "ok", kind = "invariant", run = "sh tests/Fares.Api.Tests/x.sh", timeoutSeconds = 30 } } },
        },
    });

    private async Task<TeamHarness> RigAsync(string? acceptanceCommand = null, string? tokenLintCommand = null, string? tokens = null, string? suite = "true",
        Func<ISandboxFactory, ISandboxFactory>? wrapSandboxes = null)
    {
        var h = await TeamHarness.CreateAsync(new ScriptedChatClient(), new Limits(8, 3), suiteCommand: suite, wrapSandboxes: wrapSandboxes,
            shapeHandover: b =>
            {
                var json = JsonNode.Parse(Core.HandoverJson(b))!.AsObject();
                if (acceptanceCommand is not null)
                    json["acceptanceSpecs"] = JsonNode.Parse($$"""[{"path":"{{Spec}}","hash":"a"},{"path":"{{Stray}}","hash":"b"}]""");
                if (tokens is not null) json["designTokens"] = tokens;
                return Core.ParseHandover(json.ToJsonString());
            },
            shapeSettings: s => s with { Verify = s.Verify with { AcceptanceCommand = acceptanceCommand ?? s.Verify.AcceptanceCommand }, Ui = s.Ui with { TokenLintCommand = tokenLintCommand } });
        _harnesses.Add(h);
        var copy = h.Services.Settings.Workspace.HandoverCopyPath(Run);
        Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
        await File.WriteAllTextAsync(copy, Core.HandoverJson(h.Handover));
        await File.WriteAllTextAsync(h.Services.Settings.Workspace.PlanPath(Run), Plan(h.Handover));
        return h;
    }

    private static Task<List<VerifyOutcome>> CheckAsync(TeamHarness h) =>
        FullCheck.RunAsync(h.Services, Run, h.Services.Git.IntegrationPath(Run), CancellationToken.None);

    [Fact]
    public async Task A_repo_with_nothing_optional_configured_returns_the_suite_outcome_and_says_decision_checks_were_skipped()
    {
        var h = await RigAsync();
        var outcomes = await CheckAsync(h);

        var suite = Assert.Single(outcomes);
        Assert.Equal(("integration tests", 0), (suite.Name, suite.ExitCode));
        Assert.Contains(h.Ledger.Events, e => e.Outcome == "skipped_decision_checks");
    }

    [Fact]
    public async Task A_failing_suite_comes_back_as_an_outcome_and_the_rest_of_the_check_still_runs()
    {
        var h = await RigAsync(suite: "exit 3");
        var outcomes = await CheckAsync(h);

        Assert.Equal(3, Assert.Single(outcomes).ExitCode);
        var events = h.Ledger.Events.ToList();
        var suiteFailed = events.FindIndex(e => e.Kind == LedgerKinds.Verify && e.Outcome == "failed" && e.Payload!.Contains("\"integration tests\""));
        var decisionChecks = events.FindIndex(e => e.Outcome == "skipped_decision_checks");
        Assert.True(suiteFailed >= 0 && decisionChecks > suiteFailed, $"suite failure at {suiteFailed}, decision checks at {decisionChecks}"); // the last check ran after the failure
    }

    [Fact]
    public async Task The_full_check_waits_for_the_machine_slot_another_process_holds_and_runs_once_it_is_released()
    {
        var slot = Path.Combine(Path.GetTempPath(), $"fullcheck-slot-{Guid.NewGuid():N}.lock");
        var h = await RigAsync(wrapSandboxes: inner =>
            new GatedSandboxFactory(inner, new HeavyGate(2, new MachineSlot(slot, poll: TimeSpan.FromMilliseconds(20)))));
        try
        {
            Task<List<VerifyOutcome>> check;
            using (new FileStream(slot, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None)) // another Factory's full check
            {
                check = CheckAsync(h);
                await Task.Delay(500);
                Assert.False(check.IsCompleted);
                Assert.DoesNotContain(h.Ledger.Events, e => e.Kind == LedgerKinds.Verify); // not even the suite started
            }
            var suite = Assert.Single(await check.WaitAsync(TimeSpan.FromMinutes(2)));
            Assert.Equal(("integration tests", 0), (suite.Name, suite.ExitCode));
        }
        finally { File.Delete(slot); }
    }

    [Fact]
    public async Task No_suite_command_and_no_test_project_is_ledgered_not_failed()
    {
        var h = await RigAsync(suite: null);
        var outcomes = await CheckAsync(h);

        Assert.Empty(outcomes);
        Assert.Contains(h.Ledger.Events, e => e.Outcome == "no_suite");
    }

    [Fact]
    public async Task Failing_acceptance_specs_blame_the_tasks_that_change_their_element()
    {
        var h = await RigAsync(acceptanceCommand: ReportCommand(FailingReport));
        var outcomes = await CheckAsync(h);

        var acceptance = Assert.Single(outcomes, o => o.Name == "acceptance");
        Assert.Equal(1, acceptance.ExitCode);
        Assert.Contains($"{Spec} (acceptance AC-1 on {Api}) failed; tasks: T-001", acceptance.OutputTail);
        Assert.Contains($"{Stray} failed (not an acceptance spec path)", acceptance.OutputTail);
        var row = Assert.Single(h.Ledger.Events, e => e.Kind == LedgerKinds.UiAcceptanceFailed);
        Assert.Equal(("T-001", Api), (row.TaskId, row.Element));
        Assert.Contains(h.Ledger.Events, e => e.Kind == LedgerKinds.AcceptanceBaseline); // "still works" is compared either way
    }

    [Fact]
    public async Task Passing_acceptance_specs_are_a_pass_with_no_blame()
    {
        var h = await RigAsync(acceptanceCommand: ReportCommand(PassingReport));
        var outcomes = await CheckAsync(h);

        Assert.Equal(0, Assert.Single(outcomes, o => o.Name == "acceptance").ExitCode);
        Assert.DoesNotContain(h.Ledger.Events, e => e.Kind == LedgerKinds.UiAcceptanceFailed);
    }

    [Fact]
    public async Task Without_frozen_acceptance_specs_the_acceptance_check_does_not_run()
    {
        var h = await RigAsync();
        Assert.DoesNotContain(await CheckAsync(h), o => o.Name == "acceptance");
    }

    private static string Violation(string file) =>
        $$"""[{"source":"$ROOT/{{file}}","warnings":[{"line":7,"rule":"declaration-strict-value","text":"raw colour"}]}]""";

    [Fact]
    public async Task Token_lint_violations_are_blamed_on_the_task_that_writes_the_file_and_orphans_are_named()
    {
        var report = $$"""[{"source":"$ROOT/src/Fares.Api/a.css","warnings":[{"line":7,"rule":"declaration-strict-value","text":"raw colour"}]},{"source":"$ROOT/elsewhere/b.css","warnings":[{"line":2,"rule":"declaration-strict-value","text":"raw size"}]}]""";
        var h = await RigAsync(tokenLintCommand: LintCommand(report), tokens: GoodTokens);
        var outcomes = await CheckAsync(h);

        var lint = Assert.Single(outcomes, o => o.Name == "token lint");
        Assert.Contains("raw values in files written by task T-001", lint.OutputTail);
        Assert.Contains("elsewhere/b.css has raw values but no task writes it", lint.OutputTail);
        Assert.Contains("src/Fares.Api/a.css:7 declaration-strict-value: raw colour", lint.OutputTail);
        var row = Assert.Single(h.Ledger.Events, e => e.Kind == LedgerKinds.TokenLintViolation);
        Assert.Equal("T-001", row.TaskId);
        Assert.Equal(1, lint.ExitCode); // a report with violations is a failure even when the command exited 0
    }

    [Fact]
    public async Task A_clean_token_lint_passes_without_blaming_anyone()
    {
        var h = await RigAsync(tokenLintCommand: LintCommand("[]"), tokens: GoodTokens);
        var outcomes = await CheckAsync(h);

        Assert.Equal(0, Assert.Single(outcomes, o => o.Name == "token lint").ExitCode);
        Assert.DoesNotContain(h.Ledger.Events, e => e.Kind == LedgerKinds.TokenLintViolation);
    }

    [Fact]
    public async Task Text_below_the_minimum_size_fails_before_the_lint_runs()
    {
        var small = """{"font":{"size":{"body":{"$type":"dimension","$value":"12px"}}}}""";
        var h = await RigAsync(tokenLintCommand: LintCommand(Violation("src/Fares.Api/a.css")), tokens: small);
        var outcomes = await CheckAsync(h);

        var tokens = Assert.Single(outcomes, o => o.Name == "design tokens");
        Assert.Equal(1, tokens.ExitCode);
        Assert.Contains("font-size-body is 12px, below the 16px minimum text size", tokens.OutputTail);
        Assert.DoesNotContain(outcomes, o => o.Name == "token lint");
        Assert.Contains(h.Ledger.Events, e => e.Outcome == "design_tokens_invalid");
    }

    [Fact]
    public async Task Malformed_tokens_fail_with_the_parser_errors()
    {
        var h = await RigAsync(tokenLintCommand: LintCommand("[]"), tokens: """{"color":{"brand":{"$value":"#fff"}}}""");
        var tokens = Assert.Single(await CheckAsync(h), o => o.Name == "design tokens");
        Assert.Contains("color-brand: no $type", tokens.OutputTail);
    }

    [Fact]
    public async Task Token_lint_is_skipped_when_the_repo_has_no_lint_command_or_the_handover_no_tokens()
    {
        var noCommand = await RigAsync(tokens: GoodTokens);
        Assert.DoesNotContain(await CheckAsync(noCommand), o => o.Name is "token lint" or "design tokens");
        var noTokens = await RigAsync(tokenLintCommand: LintCommand("[]"));
        Assert.DoesNotContain(await CheckAsync(noTokens), o => o.Name is "token lint" or "design tokens");
    }
}
