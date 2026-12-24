using Microsoft.FSharp.Core;
using System.Text.Json;
using Factory.Core;
using Factory.Harness;
using Factory.Harness.Sandbox;
using Factory.Integration.Tests.Support;
using Factory.S2;
using Factory.S2.Git;
using Factory.S2.Verify;
using Xunit;

namespace Factory.Integration.Tests.Verify;

using Core = Factory.Core.Core;

/// Show checks (see, gone) in the real runner image. The test file is the one designc generates (Fixtures/scenarios/bookings.scenarios.page.test.tsx,
/// a copy of designc's golden for rooms and bookings), retargeted at the fixture's bordereaux screen. Scenario RM-1-ts-01 has no effect (it only checks
/// what the screen shows), RM-1-ts-02 has one and also states that the other guest's booking stays open.
/// A page that does it right passes; one that changes every row fails RM-1-ts-02 as `shows`; one that never updates fails as `shows` too.
/// Opt-in (FACTORY_TEST_DOCKER=1, FACTORY_CONTAINER_ENGINE=docker).
[Trait("needs", "docker")]
public sealed class ScenarioShowsDockerTests : IDisposable
{
    private static readonly bool Docker = Environment.GetEnvironmentVariable("FACTORY_TEST_DOCKER") == "1";
    private readonly string _state = Directory.CreateTempSubdirectory("scenario-shows-docker").FullName;
    private int _n;

    private static string TestText() => File.ReadAllText(Path.Combine(UiPreviewFixture.FixtureRoot, "..", "scenarios", "bookings.scenarios.page.test.tsx"))
        .Replace("../specs/bookings.json", "../specs/bordereaux.json").Replace("\"../../src/pages/BookingsPage\"", "\"../../src/BordereauxList\"").Replace("[\"BookingsPage\"]", "[\"BordereauxList\"]")
        .Replace("bookings scenarios", "bordereaux scenarios");

    private static ScenarioRef Scenario(string id, FSharpOption<Tuple<string, string, string>> op, int examples) =>
        new(id, op, Core.ToList(Enumerable.Range(1, examples).Select(i => Tuple.Create(i, "example " + i))));

    private async Task<(Handover H, GitWorkspace Git, string Integration, MemoryLedger Ledger)> SeedAsync(string page, string? testText = null, ScenarioRef[]? scenarios = null)
    {
        var fx = await UiPreviewFixture.CreateAsync();
        var state = Path.Combine(_state, "s" + ++_n);
        Directory.CreateDirectory(state);
        var h = UiHandoverDir.Create();
        var json = await HandoverInput.ResolveAsync(h.Dir, state, default);
        scenarios ??= [Scenario("RM-1-ts-01", FSharpOption<Tuple<string, string, string>>.None, 2),
                       Scenario("RM-1-ts-02", FSharpOption<Tuple<string, string, string>>.Some(Tuple.Create("cancelBooking", "POST", "/bookings/cancel")), 1)];
        var handover = Core.ParseHandover(await File.ReadAllTextAsync(json)).WithScenarios([new ScenarioScreen("bordereaux", "BordereauxList",
            new UiText("ui-contract/tests/bordereaux.scenarios.page.test.tsx", "x", testText ?? TestText()), Core.ToList(scenarios))]);
        var runDir = Path.Combine(state, "runs", "r1");
        HandoverInput.CopyUiPreviewsToRun(handover, json, runDir);
        var git = new GitWorkspace(fx.Repo, Path.Combine(state, "ws"));
        var integration = await git.EnsureIntegrationAsync("r1", "main", default);
        await UiContractSeed.SeedAsync(git, "r1", integration, handover, runDir, default);
        File.Copy(Path.Combine(UiPreviewFixture.FixtureRoot, page, "BordereauxList.tsx"), Path.Combine(integration, "src", "BordereauxList.tsx"), overwrite: true);
        return (handover, git, integration, new MemoryLedger());
    }

    private static PlannedTask Writer() =>
        new(TaskId.NewTaskId("T-1"), "title", "instructions", Core.ToList<ElementId>([]), Core.ToList([Plans.Pattern("src/BordereauxList.tsx")]), Core.ToList<PathPattern>([]),
            Core.ToList<TaskId>([]), Core.ToList<DecisionId>([]), Core.ToList<VerifyEntry>([]), FSharpOption<string>.None);

    private static string Tail = "";

    private sealed record Ran(JsonElement Verify, List<LedgerEvent> Failed, string Summary);

    private static async Task<Ran> RunAsync((Handover H, GitWorkspace Git, string Integration, MemoryLedger Ledger) s)
    {
        var outcomes = await new UiPageCheck(s.Ledger, new DockerSandboxFactory(new DockerSandboxOptions()), UiPageCheck.DefaultCommand)
            .RunAsync("r1", s.H, Core.ToList([Writer()]), s.Git, s.Integration, TimeSpan.FromMinutes(10), default);
        Tail = string.Join("\n", outcomes.Select(o => o.OutputTail));
        var verify = s.Ledger.Events.Where(e => e.Kind == LedgerKinds.Verify).Select(e => JsonDocument.Parse(e.Payload!).RootElement.Clone())
            .Single(v => v.GetProperty("name").GetString() == "scenario:bordereaux");
        return new Ran(verify, [.. s.Ledger.Events.Where(e => e.Kind == LedgerKinds.UiCheckFailed && e.Payload!.Contains("\"scenario\""))], Tail);
    }

    private static List<(string Criterion, string Kind)> Failures(Ran r) =>
        [.. r.Verify.GetProperty("failures").EnumerateArray().Select(f => (f.GetProperty("criterion").GetString()!, f.GetProperty("kind").GetString()!))];

    [Fact]
    public async Task A_page_that_does_it_right_passes_both_the_screen_only_scenario_and_the_one_with_an_effect()
    {
        if (!Docker) return;
        var good = await RunAsync(await SeedAsync("BookingsGood"));
        Assert.True(good.Verify.GetProperty("ExitCode").GetInt32() == 0, good.Verify.GetRawText() + Tail);
        Assert.Empty(good.Failed);
    }

    [Fact]
    public async Task A_page_that_changes_every_row_fails_the_counter_example_as_shows_and_the_agent_is_told_what_should_have_been_on_screen()
    {
        if (!Docker) return;
        var bad = await RunAsync(await SeedAsync("BookingsAllRows"));
        Assert.Equal(1, bad.Verify.GetProperty("ExitCode").GetInt32());
        Assert.Equal([("RM-1-ts-02 example 1", "shows")], Failures(bad));
        var row = JsonDocument.Parse(Assert.Single(bad.Failed).Payload!).RootElement;
        Assert.Equal("shows", row.GetProperty("scenarioKind").GetString());
        var detail = row.GetProperty("detail").GetString()!;
        Assert.Contains("RM-1-ts-02 example 1", detail);
        Assert.Contains("should have shown: Table 'Bookings' does not show 'Bo Chan R2 Cancelled'", detail);
    }

    [Fact]
    public async Task A_page_that_never_updates_fails_every_example_as_shows()
    {
        if (!Docker) return;
        var stale = await RunAsync(await SeedAsync("BookingsStale"));
        Assert.Equal(1, stale.Verify.GetProperty("ExitCode").GetInt32());
        Assert.Equal([("RM-1-ts-01 example 1", "shows"), ("RM-1-ts-01 example 2", "shows"), ("RM-1-ts-02 example 1", "shows")], Failures(stale));
        Assert.All(stale.Failed, f => Assert.Contains("the screen should have shown", JsonDocument.Parse(f.Payload!).RootElement.GetProperty("detail").GetString()));
    }

    [Fact]
    public async Task A_scenario_with_no_effect_is_all_there_is_and_it_runs_without_any_request()
    {
        if (!Docker) return;
        var only = await RunAsync(await SeedAsync("BookingsGood", scenarios: [Scenario("RM-1-ts-01", FSharpOption<Tuple<string, string, string>>.None, 2),
            Scenario("RM-1-ts-02", FSharpOption<Tuple<string, string, string>>.Some(Tuple.Create("cancelBooking", "POST", "/bookings/cancel")), 1)]));
        Assert.True(only.Verify.GetProperty("ExitCode").GetInt32() == 0, only.Verify.GetRawText() + Tail);
        var stale = await RunAsync(await SeedAsync("BookingsStale", scenarios: [Scenario("RM-1-ts-01", FSharpOption<Tuple<string, string, string>>.None, 2),
            Scenario("RM-1-ts-02", FSharpOption<Tuple<string, string, string>>.Some(Tuple.Create("cancelBooking", "POST", "/bookings/cancel")), 1)]));
        Assert.Equal("shows", Failures(stale).First().Kind);
    }

    public void Dispose() => Directory.Delete(_state, recursive: true);
}
