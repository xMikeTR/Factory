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

/// O2 in the real runner image: the generated overlay path test (UiOverlayPathTest) runs against a small page built with `useMachine` for a page and
/// its overlays: an anchored menu that replaces itself with a modal dialog, whose Apply stages (page state `filtered`, unsaved) and never writes.
/// A correct page passes every generated test (six paths, four modal checks, one anchored check, one unsaved check). A page that sets no
/// beforeunload warning fails the paths that arrive in `filtered` and the unsaved check; a page whose Apply writes immediately fails exactly the
/// path that clicks Apply. Opt-in like the other Docker tests (FACTORY_TEST_DOCKER=1, FACTORY_CONTAINER_ENGINE=docker).
[Trait("needs", "docker")]
public sealed class UiOverlayPathDockerTests : IDisposable
{
    private static readonly bool Docker = Environment.GetEnvironmentVariable("FACTORY_TEST_DOCKER") == "1";
    private readonly string _state = Directory.CreateTempSubdirectory("ui-overlay-docker").FullName;
    public void Dispose() { try { Directory.Delete(_state, recursive: true); } catch (IOException) { } }

    private const string Combo = "  - text: Cedant\n  - combobox \"Cedant\":\n";
    private static readonly Dictionary<string, string> Approved = new()
    {
        ["ready.aria.yml"] = "- main:\n  - heading \"Bordereaux\" [level=1]\n" + Combo + "    - option \"All\" [selected]\n    - option \"Atlantic Mutual Re\"\n    - option \"Nordic Marine\"\n  - button \"Manage\"\n  - list:\n    - listitem: Atlantic Mutual Re\n    - listitem: Nordic Marine\n    - listitem: Iberia Property\n    - listitem: Pacific Casualty\n    - listitem: Atlantic Mutual Re\n",
        ["filtered.aria.yml"] = "- main:\n  - heading \"Bordereaux\" [level=1]\n" + Combo + "    - option \"All\"\n    - option \"Atlantic Mutual Re\"\n    - option \"Nordic Marine\" [selected]\n  - button \"Manage\"\n  - button \"Revert\"\n  - list:\n    - listitem: Nordic Marine\n",
        ["loading.aria.yml"] = "- main:\n  - heading \"Bordereaux\" [level=1]\n",
    };

    private static JsonNode Fixture() => JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "ui-preview-app", "overlay-machine.json")))!;

    /// `noXState`: the repo has no xstate and no @xstate/react (package.json and lock), so the run decides no machine file and the restore installs none.
    private async Task<string> RunAsync(string page, bool noXState = false)
    {
        var fx = await UiPreviewFixture.CreateAsync();
        if (noXState)
        {
            var pkg = Path.Combine(fx.Repo, "package.json");
            var node = JsonNode.Parse(File.ReadAllText(pkg))!;
            node["dependencies"]!.AsObject().Remove("xstate");
            node["dependencies"]!.AsObject().Remove("@xstate/react");
            File.WriteAllText(pkg, node.ToJsonString(new() { WriteIndented = true }));
            var lockPath = Path.Combine(fx.Repo, "package-lock.json");
            var lockNode = JsonNode.Parse(File.ReadAllText(lockPath))!;
            var pk = lockNode["packages"]!.AsObject();
            pk[""]!["dependencies"]!.AsObject().Remove("xstate");
            pk[""]!["dependencies"]!.AsObject().Remove("@xstate/react");
            pk.Remove("node_modules/xstate");
            pk.Remove("node_modules/@xstate/react");
            File.WriteAllText(lockPath, lockNode.ToJsonString(new() { WriteIndented = true }));
            await UiPreviewFixture.Git(fx.Repo, "add", "-A");
            await UiPreviewFixture.Git(fx.Repo, "commit", "-qm", "no xstate");
        }
        var f = Fixture();
        var previews = Approved.ToDictionary(p => p.Key, p => Encoding.UTF8.GetBytes(p.Value));
        var h = UiHandoverDir.Create(previews, machine: f["machine"], paths: f["paths"]);
        var json = await HandoverInput.ResolveAsync(h.Dir, _state, default);
        var handover = Core.ParseHandover(await File.ReadAllTextAsync(json));
        var runDir = Path.Combine(_state, "runs", "r1");
        HandoverInput.CopyUiPreviewsToRun(handover, json, runDir);
        var git = new GitWorkspace(fx.Repo, Path.Combine(_state, "ws"));
        var integration = await git.EnsureIntegrationAsync("r1", "main", default);
        await UiContractSeed.SeedAsync(git, "r1", integration, handover, runDir, default);
        Assert.True(File.Exists(Path.Combine(integration, "ui-contract", "tests", "bordereaux.paths.page.test.tsx")));
        // seeded beside the page, from the approved machine; none for a repo without the library
        Assert.Equal(!noXState, File.Exists(Path.Combine(integration, "src", "bordereaux.machine.g.ts")));
        var fixtures = Path.Combine(UiPreviewFixture.FixtureRoot);
        File.Copy(Path.Combine(fixtures, page, "BordereauxList.tsx"), Path.Combine(integration, "src", "BordereauxList.tsx"), overwrite: true);
        File.Copy(Path.Combine(fixtures, "overlay-machine.json"), Path.Combine(integration, "overlay-machine.json"), overwrite: true);

        await using var sandbox = await new DockerSandboxFactory(new DockerSandboxOptions()).ForTeamAsync("integration", integration, default);
        var run = await sandbox.RunAsync("npx vitest run --project ui-page ui-contract/tests/bordereaux.paths.page.test.tsx --reporter=default --reporter=json --outputFile.json=.vitest/json/paths.json",
            integration, TimeSpan.FromMinutes(10), new Dictionary<string, string> { ["CHROME_PATH"] = UiPreviewRunner.ChromePath, ["CI"] = "1" }, default);
        var report = Path.Combine(integration, ".vitest", "json", "paths.json");
        Assert.True(File.Exists(report), run.Tail(3000));
        if (noXState) Assert.False(Directory.Exists(Path.Combine(integration, "node_modules", "xstate")), "the run really had no xstate installed");
        return await File.ReadAllTextAsync(report);
    }

    [Fact]
    public async Task A_page_and_overlays_built_on_one_useMachine_pass_every_generated_test()
    {
        if (!Docker) return;
        var report = await RunAsync("OverlayGood");

        Assert.Empty(UiReport.pathFailures("bordereaux", report));
        Assert.Equal(12, UiReport.pathExecuted("bordereaux", report));
    }

    [Fact]
    public async Task A_page_that_imports_the_machine_file_the_Factory_generated_passes_every_generated_test()
    {
        if (!Docker) return;
        var report = await RunAsync("OverlayGenerated");

        Assert.Empty(UiReport.pathFailures("bordereaux", report));
        Assert.Equal(12, UiReport.pathExecuted("bordereaux", report));
    }

    [Fact]
    public async Task A_page_built_with_useReducer_in_a_repo_without_xstate_passes_every_generated_test()
    {
        if (!Docker) return;
        var report = await RunAsync("OverlayReducer", noXState: true);

        Assert.Empty(UiReport.pathFailures("bordereaux", report));
        Assert.Equal(12, UiReport.pathExecuted("bordereaux", report));
    }

    [Fact]
    public async Task A_page_with_no_beforeunload_warning_fails_the_unsaved_state_and_the_paths_that_end_in_it()
    {
        if (!Docker) return;
        var report = await RunAsync("OverlayNoWarn");

        var failed = UiReport.pathFailures("bordereaux", report).Select(f => f.Path).ToList();
        Assert.Contains("unsaved filtered: leaving the page warns", failed);
        Assert.Contains(failed, t => t.StartsWith("path 3:"));
        Assert.DoesNotContain(failed, t => t.StartsWith("overlay "));
        Assert.Equal(12, UiReport.pathExecuted("bordereaux", report));
    }

    [Fact]
    public async Task A_page_whose_Apply_writes_immediately_fails_the_path_that_clicks_Apply_and_no_other()
    {
        if (!Docker) return;
        var report = await RunAsync("OverlayWriteOnApply");

        var failure = Assert.Single(UiReport.pathFailures("bordereaux", report));
        Assert.StartsWith("path 4:", failure.Path);
        Assert.Contains("write request", failure.Detail);
        Assert.Equal(12, UiReport.pathExecuted("bordereaux", report));
    }
}
