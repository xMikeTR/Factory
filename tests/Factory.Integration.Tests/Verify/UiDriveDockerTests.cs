using System.Text;
using System.Text.Json.Nodes;
using Factory.Core;
using Factory.Harness.Sandbox;
using Factory.S2;
using Factory.S2.Git;
using Factory.S2.Verify;
using Factory.Integration.Tests.Support;
using Xunit;

namespace Factory.Integration.Tests.Verify;

using Core = Factory.Core.Core;

/// A state that only a failing write reaches (`failed` after Save returns 500), in the real runner image. The generated tests do not mount
/// the page in that state: they drive the steps from the machine (a click on Save), hold the write while the page shows `saving`, then fail
/// it with the state's error, and compare the page with the approved ARIA tree of each state. A page that shows the approved error passes;
/// one that shows other text fails; a machine whose way into the state has a step with no control is reported `could_not_run`, naming it.
/// Opt-in (FACTORY_TEST_DOCKER=1, FACTORY_CONTAINER_ENGINE=docker). Only ARIA trees are approved here, so the run is the path test file.
[Trait("needs", "docker")]
public sealed class UiDriveDockerTests : IDisposable
{
    private static readonly bool Docker = Environment.GetEnvironmentVariable("FACTORY_TEST_DOCKER") == "1";
    private const string SaveError = "Save failed. Your changes are still here";
    private readonly string _state = Directory.CreateTempSubdirectory("ui-drive-docker").FullName;
    public void Dispose() { try { Directory.Delete(_state, recursive: true); } catch (IOException) { } }

    private const string Head = "- main:\n  - heading \"Bordereaux\" [level=1]\n  - button \"Save\"\n";
    private const string List = "  - list:\n    - listitem: Atlantic Mutual Re\n    - listitem: Nordic Marine\n    - listitem: Iberia Property\n    - listitem: Pacific Casualty\n    - listitem: Atlantic Mutual Re\n";

    private static readonly Dictionary<string, string> Approved = new()
    {
        ["loading.aria.yml"] = Head + "  - paragraph: Loading\n",
        ["ready.aria.yml"] = Head + List,
        ["saving.aria.yml"] = Head + "  - paragraph: Saving\n" + List,
        ["failed.aria.yml"] = Head + $"  - alert: {SaveError}\n" + List,
    };

    private static string WithSaveStates(string specText)
    {
        var spec = JsonNode.Parse(specText)!;
        var states = spec["states"]!.AsObject();
        states["saving"] = new JsonObject { ["pending"] = new JsonArray("bordereaux"), ["description"] = "Save in progress" };
        states["failed"] = new JsonObject { ["failed"] = new JsonArray("bordereaux"), ["error"] = SaveError, ["description"] = "The save failed" };
        return spec.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true });
    }

    private static JsonObject Step(string from, string ev, JsonNode on, string to) => new() { ["from"] = from, ["event"] = ev, ["on"] = on, ["to"] = to };

    /// loading > ready > saving > failed. `stageWithControl` false puts a `stage` event (no control) between ready and saving.
    private static (JsonNode Machine, JsonArray Paths) Machine(bool stageWithControl)
    {
        var arrives = Step("loading", "DATA_ARRIVES", new JsonObject { ["event"] = "data arrives" }, "ready");
        var save = Step(stageWithControl ? "ready" : "staging", "CLICK_SAVE", new JsonObject { ["click"] = new JsonObject { ["role"] = "button", ["name"] = "Save" } }, "saving");
        var fails = Step("saving", "SAVE_FAILS", new JsonObject { ["event"] = "save fails" }, "failed");
        var steps = new JsonArray(arrives, save, fails);
        if (!stageWithControl) steps.Insert(1, Step("ready", "STAGE", new JsonObject { ["event"] = "stage" }, "staging"));
        var machine = new JsonObject { ["id"] = "bordereaux", ["initial"] = "loading", ["states"] = new JsonObject() };
        var paths = new JsonArray(new JsonObject { ["target"] = "failed", ["steps"] = steps });
        return (machine, paths);
    }

    private async Task<(string Report, string Seeded)> RunAsync(string page, bool stageWithControl, string file = "bordereaux.paths.page.test.tsx")
    {
        var fx = await UiPreviewFixture.CreateAsync();
        var (machine, paths) = Machine(stageWithControl);
        var previews = Approved.ToDictionary(p => p.Key, p => Encoding.UTF8.GetBytes(p.Value));
        var h = UiHandoverDir.Create(previews, spec: WithSaveStates, machine: machine, paths: paths);
        var json = await HandoverInput.ResolveAsync(h.Dir, _state, default);
        var handover = Core.ParseHandover(await File.ReadAllTextAsync(json));
        var runDir = Path.Combine(_state, "runs", "r1");
        HandoverInput.CopyUiPreviewsToRun(handover, json, runDir);
        var git = new GitWorkspace(fx.Repo, Path.Combine(_state, "ws"));
        var integration = await git.EnsureIntegrationAsync("r1", "main", default);
        await UiContractSeed.SeedAsync(git, "r1", integration, handover, runDir, default);
        var test = Path.Combine(integration, "ui-contract", "tests", file);
        Assert.True(File.Exists(test));
        File.Copy(Path.Combine(UiPreviewFixture.FixtureRoot, page, "BordereauxList.tsx"), Path.Combine(integration, "src", "BordereauxList.tsx"), overwrite: true);

        await using var sandbox = await new DockerSandboxFactory(new DockerSandboxOptions()).ForTeamAsync("integration", integration, default);
        var run = await sandbox.RunAsync("npx vitest run --project ui-page ui-contract/tests/" + file + "  --reporter=default --reporter=json --outputFile.json=.vitest/json/paths.json",
            integration, TimeSpan.FromMinutes(10), new Dictionary<string, string> { ["CHROME_PATH"] = UiPreviewRunner.ChromePath, ["CI"] = "1" }, default);
        var report = Path.Combine(integration, ".vitest", "json", "paths.json");
        Assert.True(File.Exists(report), run.Tail(3000));
        return (await File.ReadAllTextAsync(report), await File.ReadAllTextAsync(test));
    }

    [Fact]
    public async Task A_page_that_shows_the_approved_error_when_the_save_fails_passes_the_path_that_ends_in_failed()
    {
        if (!Docker) return;
        var (report, test) = await RunAsync("DriveGood", stageWithControl: true);

        Assert.Contains("walkFailing", test);
        Assert.True(UiReport.pathFailures("bordereaux", report).IsEmpty, report);
        Assert.Equal(1, UiReport.pathExecuted("bordereaux", report));
    }

    /// The page test mounts nothing for `failed`: it drives the click and fails the write. Only ARIA trees are approved here, so only the `failed aria` test is read.
    [Theory]
    [InlineData("DriveGood", "passed")]
    [InlineData("DriveWrong", "failed")]
    public async Task The_page_test_reaches_failed_by_failing_the_save_and_compares_the_approved_tree(string page, string outcome)
    {
        if (!Docker) return;
        var (report, test) = await RunAsync(page, stageWithControl: true, file: "bordereaux.page.test.tsx");

        Assert.Contains("await drive(\"failed\", \"ready\"", test);
        var status = JsonNode.Parse(report)!["testResults"]!.AsArray().SelectMany(f => f!["assertionResults"]!.AsArray())
            .Single(t => t!["title"]!.GetValue<string>() == "failed aria")!["status"]!.GetValue<string>();
        Assert.Equal(outcome, status);
    }

    [Fact]
    public async Task A_page_that_shows_other_text_when_the_save_fails_fails_that_path()
    {
        if (!Docker) return;
        var (report, _) = await RunAsync("DriveWrong", stageWithControl: true);

        var failure = Assert.Single(UiReport.pathFailures("bordereaux", report));
        Assert.Equal("path 1: loading > ready > saving > failed", failure.Path);
    }

    [Fact]
    public async Task A_way_into_the_state_that_has_a_step_without_a_control_is_reported_could_not_run_and_names_the_step()
    {
        if (!Docker) return;
        var (report, test) = await RunAsync("DriveGood", stageWithControl: false);

        var failure = Assert.Single(UiReport.pathFailures("bordereaux", report));
        Assert.Contains("could_not_run:", failure.Detail);
        Assert.Contains("STAGE", failure.Detail);
        Assert.DoesNotContain("walkFailing(paths[0]", test);
    }
}
