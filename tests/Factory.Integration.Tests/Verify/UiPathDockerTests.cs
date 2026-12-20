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

/// B3 in the real runner image: the generated path test (`ui-contract/tests/<screen>.paths.page.test.tsx`, UiPathTest) runs in the app's
/// Vitest browser project against a page built with `useMachine` (xstate + @xstate/react, installed by the restore window from the fixture
/// app's lockfile). Two paths from the pinned designc machine: `loading > ready` and `loading > ready > filtered` (a fill on the Cedant
/// combobox). A correct page passes both; a page whose machine takes the wrong transition fails the second, named by its path.
/// Opt-in (FACTORY_TEST_DOCKER=1, FACTORY_CONTAINER_ENGINE=docker). Only the ARIA trees along the paths are approved here, so the run is
/// limited to the path test file; the pixel page tests belong to the other Docker tests.
[Trait("needs", "docker")]
public sealed class UiPathDockerTests : IDisposable
{
    private static readonly bool Docker = Environment.GetEnvironmentVariable("FACTORY_TEST_DOCKER") == "1";
    private readonly string _state = Directory.CreateTempSubdirectory("ui-path-docker").FullName;
    public void Dispose() { try { Directory.Delete(_state, recursive: true); } catch (IOException) { } }

    // What the approved ARIA tree of each state is for the fixture page (the state's data decides the list; the filter decides "filtered").
    private static readonly Dictionary<string, string> Approved = new()
    {
        ["loading.aria.yml"] = "- main:\n  - heading \"Bordereaux\" [level=1]\n  - text: Cedant\n  - combobox \"Cedant\":\n    - option \"All\" [selected]\n    - option \"Atlantic Mutual Re\"\n    - option \"Nordic Marine\"\n  - paragraph: Loading\n",
        ["ready.aria.yml"] = "- main:\n  - heading \"Bordereaux\" [level=1]\n  - text: Cedant\n  - combobox \"Cedant\":\n    - option \"All\" [selected]\n    - option \"Atlantic Mutual Re\"\n    - option \"Nordic Marine\"\n  - list:\n    - listitem: Atlantic Mutual Re\n    - listitem: Nordic Marine\n    - listitem: Iberia Property\n    - listitem: Pacific Casualty\n    - listitem: Atlantic Mutual Re\n",
        ["filtered.aria.yml"] = "- main:\n  - heading \"Bordereaux\" [level=1]\n  - text: Cedant\n  - combobox \"Cedant\":\n    - option \"All\"\n    - option \"Atlantic Mutual Re\"\n    - option \"Nordic Marine\" [selected]\n  - list:\n    - listitem: Nordic Marine\n",
    };

    private static (JsonNode Machine, JsonArray Paths) Pinned()
    {
        var fixture = JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "designc", "handover-ui.json")))!;
        var screen = fixture["screens"]![0]!;
        var all = screen["paths"]!.AsArray();
        // `loading > ready` and `loading > ready > filtered`: the event path and the one that acts on the page.
        var two = new JsonArray(all.Select(p => (p!["target"]!.GetValue<string>(), p["steps"]!.AsArray().Count)).Zip(all)
            .Where(x => x.First is ("ready", 1) or ("filtered", 2)).Select(x => x.Second!.DeepClone()).ToArray());
        return (screen["machine"]!, two);
    }

    /// Runs the generated path test against the given page and returns Vitest's JSON report.
    private async Task<string> RunAsync(string page)
    {
        var fx = await UiPreviewFixture.CreateAsync();
        var (machine, paths) = Pinned();
        Assert.Equal(2, paths.Count);
        var previews = Approved.ToDictionary(p => p.Key, p => Encoding.UTF8.GetBytes(p.Value));
        var h = UiHandoverDir.Create(previews, machine: machine, paths: paths);
        var json = await HandoverInput.ResolveAsync(h.Dir, _state, default);
        var handover = Core.ParseHandover(await File.ReadAllTextAsync(json));
        var runDir = Path.Combine(_state, "runs", "r1");
        HandoverInput.CopyUiPreviewsToRun(handover, json, runDir);
        var git = new GitWorkspace(fx.Repo, Path.Combine(_state, "ws"));
        var integration = await git.EnsureIntegrationAsync("r1", "main", default);
        await UiContractSeed.SeedAsync(git, "r1", integration, handover, runDir, default);
        Assert.True(File.Exists(Path.Combine(integration, "ui-contract", "tests", "bordereaux.paths.page.test.tsx")));
        File.Copy(Path.Combine(UiPreviewFixture.FixtureRoot, page, "BordereauxList.tsx"), Path.Combine(integration, "src", "BordereauxList.tsx"), overwrite: true);

        await using var sandbox = await new DockerSandboxFactory(new DockerSandboxOptions()).ForTeamAsync("integration", integration, default);
        var run = await sandbox.RunAsync("npx vitest run --project ui-page ui-contract/tests/bordereaux.paths.page.test.tsx --reporter=default --reporter=json --outputFile.json=.vitest/json/paths.json",
            integration, TimeSpan.FromMinutes(10), new Dictionary<string, string> { ["CHROME_PATH"] = UiPreviewRunner.ChromePath, ["CI"] = "1" }, default);
        var report = Path.Combine(integration, ".vitest", "json", "paths.json");
        Assert.True(File.Exists(report), run.Tail(3000));
        return await File.ReadAllTextAsync(report);
    }

    [Fact]
    public async Task A_page_built_with_useMachine_passes_both_generated_paths()
    {
        if (!Docker) return;
        var report = await RunAsync("MachineGood");

        Assert.Empty(UiReport.pathFailures("bordereaux", report));
        Assert.Equal(2, UiReport.pathExecuted("bordereaux", report));
    }

    [Fact]
    public async Task A_page_with_a_wrong_transition_fails_the_path_that_takes_it_and_names_that_path()
    {
        if (!Docker) return;
        var report = await RunAsync("MachineWrong");

        var failure = Assert.Single(UiReport.pathFailures("bordereaux", report));
        Assert.Equal("path 2: loading > ready > filtered", failure.Path);
        Assert.Equal(2, UiReport.pathExecuted("bordereaux", report));
    }
}
