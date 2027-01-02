using System.Text.Json.Nodes;
using Factory.Core;
using Factory.Harness;
using Factory.Harness.Sandbox;
using Factory.Harness.Verify;
using Factory.Integration.Tests.Support;
using Factory.S2;
using Factory.S2.Git;
using Factory.S2.Verify;
using Xunit;

namespace Factory.Integration.Tests;

using Core = Factory.Core.Core;

/// Which visible frozen tests already pass on the untouched base: one background run, per test, never blocking, never a failed check.
public class AcceptanceBaselineTests
{
    private const string Run = "run-baseline";
    private const string Spec = "tests/acceptance/orders/AC-1.spec.ts";

    /// A report with one test "ready" whose status is `expected` when the base holds src/marker.txt and `unexpected` when it does not.
    /// Exits 9 (no report) when the frozen spec was not copied into the checkout.
    private const string Command =
        "test -f tests/acceptance/orders/AC-1.spec.ts || exit 9; mkdir -p .factory-results; if test -f src/marker.txt; then s=expected; else s=unexpected; fi; " +
        "echo '{\"suites\":[{\"file\":\"orders/AC-1.spec.ts\",\"specs\":[{\"title\":\"ready\",\"file\":\"orders/AC-1.spec.ts\",\"ok\":true,\"tests\":[{\"status\":\"'$s'\"}]}]}]}' > .factory-results/acceptance.json; test $s = expected";

    private static async Task Git(string dir, params string[] args)
    {
        var r = await ProcessRunner.RunAsync("git", args, dir, TimeSpan.FromSeconds(30));
        Assert.True(r.Succeeded, r.Output);
    }

    private sealed record Rig(TeamHarness H, FactoryServices Svc, Handover Handover, string Root);

    private static async Task<Rig> RigAsync(bool withMarker, string command, string baseBranch = "main")
    {
        var h = await TeamHarness.CreateAsync(new ScriptedChatClient(), new Limits(8, 3));
        var root = Directory.CreateTempSubdirectory("acc-baseline").FullName;
        var repo = Path.Combine(root, "repo");
        Directory.CreateDirectory(Path.Combine(repo, "src"));
        await File.WriteAllTextAsync(Path.Combine(repo, "src", "keep.txt"), "x");
        if (withMarker) await File.WriteAllTextAsync(Path.Combine(repo, "src", "marker.txt"), "x");
        await Git(repo, "init", "-q", "-b", "main");
        await Git(repo, "config", "user.name", "factory-test");
        await Git(repo, "config", "user.email", "factory-test@localhost");
        await Git(repo, "add", "-A");
        await Git(repo, "commit", "-q", "-m", "base");

        var json = JsonNode.Parse(Core.HandoverJson(h.Handover))!.AsObject();
        json["acceptanceSpecs"] = JsonNode.Parse($$"""[{"path":"{{Spec}}","hash":"a"}]""");
        json["acceptanceChecks"] = JsonNode.Parse($$"""[{"criterion":"AC-1","spec":"{{Spec}}","cases":[{"index":0,"state":"ready","test":"ready","assertions":2}]}]""");
        var handover = Core.ParseHandover(json.ToJsonString());

        var state = Path.Combine(root, "state");
        var settings = new FactorySettings(new WorkspaceSettings(repo, Path.Combine(root, "registry"), baseBranch, state), new TaskSettings(new Limits(8, 3), ["ls"]), new VerifySettings(IntegrationTestCommand: "true", AcceptanceCommand: command), new UiSettings(), new CodegenSettings(), new MergeSettings());
        var sandboxes = new LocalSandboxFactory();
        var git = new GitWorkspace(repo, state);
        var svc = new FactoryServices(settings, h.Ledger, h.Services.Agents, new HeuristicConfigurator(), git, new VerifyRunner(h.Ledger, sandboxes, git), sandboxes, h.Services.PullRequests, h.Reviewer);
        var specFile = Path.Combine(HandoverInput.RunSpecsFolder(settings.Workspace.RunDir(Run)), Spec);
        Directory.CreateDirectory(Path.GetDirectoryName(specFile)!);
        await File.WriteAllTextAsync(specFile, "// frozen");
        return new Rig(h, svc, handover, root);
    }

    private static PlaywrightReport.TestResult Final(string status) => new(Spec, "ready", status);

    [Fact]
    public void The_report_is_read_per_test_by_file_and_title_and_only_expected_and_flaky_are_passes()
    {
        var json = """
            {"suites":[{"file":"orders/AC-1.spec.ts","specs":[
              {"title":"a","file":"orders/AC-1.spec.ts","tests":[{"status":"expected"}]},
              {"title":"b","file":"orders/AC-1.spec.ts","tests":[{"status":"flaky"}]},
              {"title":"c","file":"orders/AC-1.spec.ts","tests":[{"status":"unexpected"}]},
              {"title":"d","file":"orders/AC-1.spec.ts","tests":[{"status":"skipped"}]},
              {"title":"e","file":"orders/AC-1.spec.ts","tests":[{}]}]}]}
            """;
        var tests = PlaywrightReport.Tests(json, [Spec]);
        Assert.Equal(["a:passed", "b:passed", "c:failed", "d:skipped", "e:skipped"], tests.Select(t => $"{t.Title}:{t.Status}"));
        Assert.All(tests, t => Assert.Equal(Spec, t.File));
    }

    [Fact]
    public async Task A_test_that_passes_on_the_base_and_at_the_end_is_still_works_and_its_only_criterion_is_named()
    {
        var rig = await RigAsync(withMarker: true, Command);
        await AcceptanceBaseline.RunAsync(rig.Svc, Run, rig.Handover, default);

        var recorded = Assert.Single(rig.H.Rows(LedgerKinds.AcceptanceBaseline));
        Assert.Equal("recorded", recorded.Outcome);
        Assert.Contains("\"ms\":", recorded.Payload); // the duration is ledgered
        Assert.Contains("\"status\":\"passed\"", recorded.Payload);

        await AcceptanceBaseline.CompareAsync(rig.Svc, Run, rig.Handover, [Final("passed")], default);
        var lines = StillWorksRows.Lines(rig.H.Rows(LedgerKinds.AcceptanceBaseline));
        Assert.Contains(lines, l => l.StartsWith("AC-1: every passing test that proves it already passed before this run"));
        Assert.Contains(lines, l => l.Contains("1 of 1 passing acceptance tests already passed") && l.Contains("still works"));
    }

    [Fact]
    public async Task A_red_base_is_the_normal_case_it_says_nothing_and_is_never_a_failed_check()
    {
        var rig = await RigAsync(withMarker: false, Command);
        await AcceptanceBaseline.RunAsync(rig.Svc, Run, rig.Handover, default);
        await AcceptanceBaseline.CompareAsync(rig.Svc, Run, rig.Handover, [Final("passed")], default);

        Assert.Empty(StillWorksRows.Lines(rig.H.Rows(LedgerKinds.AcceptanceBaseline)));
        Assert.Empty(rig.H.Rows(LedgerKinds.Verify)); // no verify row at all: the explainer would read a failed one as the cause of the run
        Assert.Null(StillWorksRows.Section(rig.H.Rows(LedgerKinds.AcceptanceBaseline)));
    }

    [Fact]
    public async Task A_baseline_that_leaves_no_report_is_unknown_said_once_and_never_throws()
    {
        var rig = await RigAsync(withMarker: true, "exit 7");
        await AcceptanceBaseline.RunAsync(rig.Svc, Run, rig.Handover, default);
        Assert.Equal("unknown", Assert.Single(rig.H.Rows(LedgerKinds.AcceptanceBaseline)).Outcome);

        await AcceptanceBaseline.CompareAsync(rig.Svc, Run, rig.Handover, [Final("passed")], default);
        var lines = StillWorksRows.Lines(rig.H.Rows(LedgerKinds.AcceptanceBaseline));
        var line = Assert.Single(lines);
        Assert.Contains("unknown", line);
        Assert.DoesNotContain(rig.H.Rows(LedgerKinds.AcceptanceBaseline), r => r.Payload!.Contains("still_works\":1"));
    }

    [Fact]
    public async Task A_baseline_whose_checkout_fails_is_unknown_and_does_not_throw()
    {
        var rig = await RigAsync(withMarker: true, Command, baseBranch: "no-such-branch");
        await AcceptanceBaseline.RunAsync(rig.Svc, Run, rig.Handover, default);

        Assert.Equal("unknown", Assert.Single(rig.H.Rows(LedgerKinds.AcceptanceBaseline)).Outcome);
        Assert.False(JsonNode.Parse(File.ReadAllText(AcceptanceBaseline.PathOf(rig.Svc.Settings, Run)))!["Known"]!.GetValue<bool>());
    }

    [Fact]
    public async Task A_resume_does_not_run_the_baseline_again()
    {
        var rig = await RigAsync(withMarker: true, Command);
        await AcceptanceBaseline.RunAsync(rig.Svc, Run, rig.Handover, default);
        var rows = rig.H.Rows(LedgerKinds.AcceptanceBaseline).Count();

        AcceptanceBaseline.Start(rig.Svc, Run, rig.Handover, default);
        await AcceptanceBaseline.CompleteAsync(Run);

        Assert.Equal(rows, rig.H.Rows(LedgerKinds.AcceptanceBaseline).Count());
    }

    [Fact]
    public async Task Start_runs_in_the_background_and_complete_waits_for_it()
    {
        var rig = await RigAsync(withMarker: true, Command);
        AcceptanceBaseline.Start(rig.Svc, Run, rig.Handover, default);
        await AcceptanceBaseline.CompleteAsync(Run);

        Assert.True(File.Exists(AcceptanceBaseline.PathOf(rig.Svc.Settings, Run)));
        Assert.Equal("recorded", Assert.Single(rig.H.Rows(LedgerKinds.AcceptanceBaseline)).Outcome);
    }

    [Fact]
    public async Task No_visible_specs_means_no_baseline_run()
    {
        var rig = await RigAsync(withMarker: true, Command);
        var none = Core.ParseHandover(JsonNode.Parse(Core.HandoverJson(rig.Handover))!.AsObject().Also(o => o["acceptanceSpecs"] = new JsonArray()).ToJsonString());
        AcceptanceBaseline.Start(rig.Svc, Run, none, default);
        await AcceptanceBaseline.CompleteAsync(Run);

        Assert.Empty(rig.H.Rows(LedgerKinds.AcceptanceBaseline));
    }

    [Fact]
    public async Task Explain_and_the_pr_text_say_still_works_and_the_criterion()
    {
        var rig = await RigAsync(withMarker: true, Command);
        await AcceptanceBaseline.RunAsync(rig.Svc, Run, rig.Handover, default);
        await AcceptanceBaseline.CompareAsync(rig.Svc, Run, rig.Handover, [Final("passed")], default);
        var rows = rig.H.Ledger.Events.ToList();

        var explained = RunExplainer.Explain(rows);
        Assert.Contains(explained.Timeline, t => t.Line.Contains("AC-1: every passing test that proves it already passed"));
        var section = await AcceptanceBaseline.SectionAsync(rig.Svc, Run, default);
        Assert.Contains("### Acceptance tests", section);
        Assert.Contains("still works", section);
    }

    [Fact]
    public async Task A_run_that_ends_before_dispatch_stops_the_baseline_and_waits_for_it()
    {
        var marks = Directory.CreateTempSubdirectory("acc-abandon").FullName;
        var slow = $"touch '{marks}/started'; sleep 20; touch '{marks}/finished'";
        var rig = await RigAsync(withMarker: true, slow);
        AcceptanceBaseline.Start(rig.Svc, Run, rig.Handover, default);
        for (var i = 0; i < 100 && !File.Exists(Path.Combine(marks, "started")); i++) await Task.Delay(100);
        Assert.True(File.Exists(Path.Combine(marks, "started")));

        var clock = System.Diagnostics.Stopwatch.StartNew();
        await AcceptanceBaseline.AbandonAsync(Run); // the plan was rejected: nothing will call CompleteAsync

        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(15), $"abandon took {clock.Elapsed}");
        await Task.Delay(TimeSpan.FromSeconds(1));
        Assert.False(File.Exists(AcceptanceBaseline.PathOf(rig.Svc.Settings, Run)), "a stopped baseline records nothing");
        Assert.Empty(rig.H.Rows(LedgerKinds.AcceptanceBaseline));
        Assert.Empty(Directory.GetDirectories(Path.Combine(rig.Svc.Settings.Workspace.StateDir, "worktrees", Run), "baseline-*")); // the throwaway checkout is gone
        await AcceptanceBaseline.AbandonAsync(Run); // again: nothing left, no throw
        await AcceptanceBaseline.CompleteAsync(Run);
    }

    [Fact]
    public async Task The_baseline_payload_and_lines_never_carry_a_holdout()
    {
        var rig = await RigAsync(withMarker: true, Command);
        await AcceptanceBaseline.RunAsync(rig.Svc, Run, rig.Handover, default);
        await AcceptanceBaseline.CompareAsync(rig.Svc, Run, rig.Handover, [Final("passed")], default);
        Assert.DoesNotContain(rig.H.Rows(LedgerKinds.AcceptanceBaseline), r => r.Payload!.Contains("holdout", StringComparison.OrdinalIgnoreCase));
    }
}

internal static class Ext { public static T Also<T>(this T x, Action<T> f) { f(x); return x; } }
