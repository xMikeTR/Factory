using Factory.Core;
using Factory.Integration.Tests.Support;
using Factory.Integration.Tests.Verify;
using Xunit;

namespace Factory.Integration.Tests.Workflow;

/// Which approved placements of a bound page are missing from the repo before any task runs. It reads the way the task gate does:
/// the baseline of the base branch, every UI file, in the repo the page lives in.
public sealed class PlanPageRuleTests
{
    private const string Page = "src/BordereauxList.tsx";

    private static string[] Placements(UiHandoverDir ui) =>
        UiCodeCheck.placementIds(File.ReadAllText(Path.Combine(ui.Dir, "ui", "specs", "bordereaux.json"))).ToArray();

    /// The page keeps its layout but the placements move into a child component, as in a real app.
    private static void MovePlacementsToChild(string repo)
    {
        var page = File.ReadAllText(Path.Combine(repo, Page));
        var ids = UiInventoryIds(page);
        File.WriteAllText(Path.Combine(repo, Page), "import { Child } from './Child';\nexport const BordereauxList = () => <Child />;\n");
        File.WriteAllText(Path.Combine(repo, "src", "Child.tsx"), page);
        Assert.NotEmpty(ids);
    }

    private static IReadOnlyList<string> UiInventoryIds(string text) => Factory.S2.Quality.UiInventory.PlacementIdsIn(text);

    private static async Task Commit(string repo, params string[] git)
    {
        var r = await Factory.Harness.ProcessRunner.RunAsync("git", git, repo, TimeSpan.FromSeconds(30));
        Assert.Equal(0, r.ExitCode);
    }

    [Fact]
    public async Task Placements_in_a_child_component_count_as_there_so_a_plan_that_leaves_the_page_alone_is_accepted()
    {
        var ui = UiHandoverDir.Create();
        var s = await UiWorkflowSetup.CreateAsync(new ScriptedChatClient(), ui, seed: MovePlacementsToChild);
        using var _ = s.Harness;
        var missing = await Factory.S2.UiPlacements.PagesMissingPlacementsAsync(s.Harness.Services, s.Handover, TeamHarness.RunId, default);
        Assert.Empty(missing);
    }

    [Fact]
    public async Task A_page_with_no_placements_anywhere_is_missing_them_all()
    {
        var ui = UiHandoverDir.Create();
        var s = await UiWorkflowSetup.CreateAsync(new ScriptedChatClient(), ui, seed: repo => File.Delete(Path.Combine(repo, Page)));
        using var _ = s.Harness;
        var missing = await Factory.S2.UiPlacements.PagesMissingPlacementsAsync(s.Harness.Services, s.Handover, TeamHarness.RunId, default);
        Assert.Equal(Placements(ui).OrderBy(x => x), missing[Page].OrderBy(x => x));
    }

    [Fact]
    public async Task A_page_in_another_named_repo_is_read_there_not_in_the_primary_repo()
    {
        var ui = UiHandoverDir.Create();
        var other = Directory.CreateTempSubdirectory("ui-repo-").FullName;
        UiPreviewFixture.Copy(Path.Combine(UiPreviewFixture.FixtureRoot, "app"), other);
        await Commit(other, "init", "-q", "-b", "main");
        await Commit(other, "config", "user.name", "t");
        await Commit(other, "config", "user.email", "t@localhost");
        await Commit(other, "add", "-A");
        await Commit(other, "commit", "-q", "-m", "base");
        // The primary repo has no page at all; the page lives in the repo named Ui.
        var s = await UiWorkflowSetup.CreateAsync(new ScriptedChatClient(), ui, seed: repo => File.Delete(Path.Combine(repo, Page)),
            shapeSettings: st => st with { Workspace = st.Workspace with { Repos = new Dictionary<string, string> { ["Ui"] = other } } });
        using var _ = s.Harness;
        var missing = await Factory.S2.UiPlacements.PagesMissingPlacementsAsync(s.Harness.Services, s.Handover, TeamHarness.RunId, default);
        Assert.Empty(missing);
    }
}
