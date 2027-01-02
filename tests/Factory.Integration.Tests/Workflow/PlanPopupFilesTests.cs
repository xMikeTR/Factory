using Factory.Core;
using Factory.Integration.Tests.Support;
using Factory.Integration.Tests.Verify;
using Microsoft.FSharp.Core;
using Xunit;

namespace Factory.Integration.Tests.Workflow;

using FCore = Factory.Core.Core;

/// Which popup files the plan has to build, read from the base branch the way pages are (library loans domain: the page is LoanList's
/// stand-in `BordereauxList` of the fixture, the popup is RenewDialog), and what the planner's brief says about them.
public sealed class PlanPopupFilesTests
{
    private const string Page = "src/BordereauxList.tsx";
    private const string Place = "src/loans/RenewDialog.tsx";

    /// The fixture's page plus one popup screen placed at `place`, hosted by the page, whose spec asks for the page's placements.
    private static Handover WithPopup(Handover h, string place, string? movedFrom, bool layout = true)
    {
        var page = h.Ui.Single();
        var layoutPlan = layout
            ? FSharpOption<UiLayoutPlan>.Some(new UiLayoutPlan(place, false, FSharpOption<string>.Some(place), movedFrom is null ? FSharpOption<string>.None : FSharpOption<string>.Some(movedFrom)))
            : FSharpOption<UiLayoutPlan>.None;
        var popup = new UiScreen("renew-dialog", "RenewDialog", "", page.Spec, page.Template, page.Components, page.Previews, FSharpOption<string>.None, page.HoldoutCases,
            FCore.ToList<string>([]), FSharpOption<string>.None, FCore.ToList<UiPath>([]), FCore.ToList<string>([]), FCore.ToList<UiText>([]), FSharpOption<string>.None,
            FSharpOption<UiMachineInfo>.None, layoutPlan);
        var host = new UiScreen(page.Screen, page.Component, page.File, page.Spec, page.Template, page.Components, page.Previews, page.Holdout, page.HoldoutCases,
            page.Planned, page.Machine, page.Paths, FCore.ToList(["renew-dialog"]), page.ModalComponents, page.MachineFile, page.MachineInfo, FSharpOption<UiLayoutPlan>.None);
        // The fixture's elements do not cover the page's folder: the web app does, so a task may write there.
        var web = new ElementSpec(ElementId.NewElementId("web"), "web", FCore.ToList([PathPatternModule.createOrFail("src/**")]), RiskLevel.Low, true,
            FSharpOption<string>.None, FSharpOption<string>.None, FCore.ToList<ElementGap>([]), FSharpOption<string>.None);
        return h.WithElements([.. h.Elements, web]).WithUi(FCore.ToList([host, popup]));
    }

    /// A copy of the page's code as the popup file: it holds every placement of the spec.
    private static void BuiltPopup(string repo) =>
        File.Copy(Path.Combine(repo, Page), Path.Combine(Directory.CreateDirectory(Path.Combine(repo, "src", "loans")).FullName, "RenewDialog.tsx"));

    [Fact]
    public async Task A_popup_file_that_is_not_on_the_base_branch_needs_building_and_names_its_page()
    {
        var s = await UiWorkflowSetup.CreateAsync(new ScriptedChatClient(), UiHandoverDir.Create());
        using var _ = s.Harness;
        var files = await Factory.S2.UiPlacements.PopupFilesToBuildAsync(s.Harness.Services, WithPopup(s.Handover, Place, null), TeamHarness.RunId, default);
        var f = Assert.Single(files);
        Assert.Equal(Place, f.File);
        Assert.Equal(["renew-dialog"], f.Popups.ToArray());
        Assert.Equal([Page], f.Hosts.ToArray());
        var brief = Factory.S2.UiGeneratedTestsBrief.PopupFilesSection(files)!;
        Assert.Contains(Place, brief);
        Assert.Contains("renew-dialog", brief);
        Assert.Contains("dependsOn", brief);
    }

    [Fact]
    public async Task A_built_popup_file_is_left_to_the_planner_unless_the_popup_moves()
    {
        var s = await UiWorkflowSetup.CreateAsync(new ScriptedChatClient(), UiHandoverDir.Create(), seed: BuiltPopup);
        using var _ = s.Harness;
        Assert.Empty(await Factory.S2.UiPlacements.PopupFilesToBuildAsync(s.Harness.Services, WithPopup(s.Handover, Place, null), TeamHarness.RunId, default));
        var moving = await Factory.S2.UiPlacements.PopupFilesToBuildAsync(s.Harness.Services, WithPopup(s.Handover, Place, "src/old/RenewDialog.tsx"), TeamHarness.RunId, default);
        Assert.Equal("src/old/RenewDialog.tsx", Assert.Single(moving).MovedFrom!.Value);
        Assert.Contains("src/old/RenewDialog.tsx", Factory.S2.UiGeneratedTestsBrief.PopupFilesSection(moving)!);
    }

    [Fact]
    public async Task A_popup_file_no_task_may_write_is_not_asked_for()
    {
        var s = await UiWorkflowSetup.CreateAsync(new ScriptedChatClient(), UiHandoverDir.Create());
        using var _ = s.Harness;
        Assert.Empty(await Factory.S2.UiPlacements.PopupFilesToBuildAsync(s.Harness.Services, WithPopup(s.Handover, "outside-every-area/RenewDialog.tsx", null), TeamHarness.RunId, default));
    }

    [Fact]
    public async Task A_popup_without_a_layout_or_place_is_never_listed()
    {
        var s = await UiWorkflowSetup.CreateAsync(new ScriptedChatClient(), UiHandoverDir.Create());
        using var _ = s.Harness;
        Assert.Empty(await Factory.S2.UiPlacements.PopupFilesToBuildAsync(s.Harness.Services, WithPopup(s.Handover, Place, null, layout: false), TeamHarness.RunId, default));
        Assert.Null(Factory.S2.UiGeneratedTestsBrief.PopupFilesSection([]));
    }

    [Fact]
    public async Task A_popup_file_is_looked_up_in_the_repo_named_Ui_not_the_primary_one()
    {
        var other = Directory.CreateTempSubdirectory("ui-repo-").FullName;
        UiPreviewFixture.Copy(Path.Combine(UiPreviewFixture.FixtureRoot, "app"), other);
        BuiltPopup(other);
        foreach (var args in new[] { new[] { "init", "-q", "-b", "main" }, ["config", "user.name", "t"], ["config", "user.email", "t@localhost"], ["add", "-A"], ["commit", "-q", "-m", "base"] })
            Assert.Equal(0, (await Factory.Harness.ProcessRunner.RunAsync("git", args, other, TimeSpan.FromSeconds(30))).ExitCode);
        // The primary repo lacks the popup file; the Ui repo has it built, so nothing is left to build and the file is not asked for twice.
        var s = await UiWorkflowSetup.CreateAsync(new ScriptedChatClient(), UiHandoverDir.Create(),
            shapeSettings: st => st with { Workspace = st.Workspace with { Repos = new Dictionary<string, string> { ["Ui"] = other } } });
        using var _ = s.Harness;
        Assert.Empty(await Factory.S2.UiPlacements.PopupFilesToBuildAsync(s.Harness.Services, WithPopup(s.Handover, Place, null), TeamHarness.RunId, default));
        var moved = await Factory.S2.UiPlacements.PopupFilesToBuildAsync(s.Harness.Services, WithPopup(s.Handover, Place, "src/old/RenewDialog.tsx"), TeamHarness.RunId, default);
        Assert.Equal("Ui", Assert.Single(moved).Repo!.Value);
    }
}
