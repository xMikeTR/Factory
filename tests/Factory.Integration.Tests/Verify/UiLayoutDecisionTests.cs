using Factory.Core;
using Factory.Harness.Registry;
using Factory.Integration.Tests.Support;
using Factory.S2;
using Microsoft.FSharp.Core;
using Xunit;

namespace Factory.Integration.Tests.Verify;

using FCore = Factory.Core.Core;

/// Where a popup's component goes is decided once from the base branch and kept in the run folder (library loans domain).
public sealed class UiLayoutDecisionTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("ui-layout").FullName;
    public void Dispose() { try { Directory.Delete(_root, recursive: true); } catch (IOException) { } }

    private string Repo(params (string Path, string Code)[] files)
    {
        var dir = Path.Combine(_root, "repo-" + Guid.NewGuid().ToString("N")[..6]);
        foreach (var (p, code) in files) { Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(dir, p))!); File.WriteAllText(Path.Combine(dir, p), code); }
        Directory.CreateDirectory(dir);
        return dir;
    }

    private async Task<Handover> HandoverAsync(string planned, bool shared)
    {
        var h = UiHandoverDir.Create();
        var loaded = await new DesigncHandoverReader().LoadAsync(h.Dir, S2Config.Default, CancellationToken.None);
        var page = loaded.Ui.Single();
        var popup = new UiScreen("renew-dialog", "RenewDialog", "", page.Spec, page.Template, page.Components, page.Previews, FSharpOption<string>.None, page.HoldoutCases,
            FCore.ToList<string>([]), FSharpOption<string>.None, FCore.ToList<UiPath>([]), FCore.ToList<string>([]), FCore.ToList<UiText>([]), FSharpOption<string>.None,
            FSharpOption<UiMachineInfo>.None, FSharpOption<UiLayoutPlan>.Some(new UiLayoutPlan(planned, shared, FSharpOption<string>.None, FSharpOption<string>.None)));
        var host = new UiScreen(page.Screen, page.Component, page.File, page.Spec, page.Template, page.Components, page.Previews, page.Holdout, page.HoldoutCases,
            page.Planned, page.Machine, page.Paths, FCore.ToList(["renew-dialog"]), page.ModalComponents, page.MachineFile, page.MachineInfo, FSharpOption<UiLayoutPlan>.None);
        return loaded.WithUi(FCore.ToList([host, popup]));
    }

    private const string Dialog = "export function RenewDialog() { return <div role=\"dialog\" /> }";

    private static string Placed(Handover h) => h.Ui.Single(s => s.Screen == "renew-dialog").Layout!.Value.Place!.Value;

    [Fact]
    public async Task The_planned_file_wins_when_it_exists()
    {
        var run = Path.Combine(_root, "run1");
        var repo = Repo(("src/loans/RenewDialog.tsx", Dialog), ("src/old/RenewDialog.tsx", Dialog));
        var h = await HandoverAsync("src/loans/RenewDialog.tsx", false);
        UiContractSeed.DecideLayouts(h, run, repo);
        Assert.Equal("src/loans/RenewDialog.tsx", Placed(UiContractSeed.WithLayoutPlaces(h, run)));
    }

    [Fact]
    public async Task A_popup_in_one_other_file_stays_there_unless_the_plan_is_shared()
    {
        var repo = Repo(("src/old/RenewDialog.tsx", Dialog), ("src/loans/LoanList.tsx", "export const LoanList = () => null"));
        var own = await HandoverAsync("src/loans/RenewDialog.tsx", false);
        UiContractSeed.DecideLayouts(own, Path.Combine(_root, "own"), repo);
        Assert.Equal("src/old/RenewDialog.tsx", Placed(UiContractSeed.WithLayoutPlaces(own, Path.Combine(_root, "own"))));

        var shared = await HandoverAsync("src/loans/LoanDialogs.tsx", true);
        UiContractSeed.DecideLayouts(shared, Path.Combine(_root, "shared"), repo);
        var layout = UiContractSeed.WithLayoutPlaces(shared, Path.Combine(_root, "shared")).Ui.Single(s => s.Screen == "renew-dialog").Layout!.Value;
        Assert.Equal(("src/loans/LoanDialogs.tsx", "src/old/RenewDialog.tsx"), (layout.Place!.Value, layout.MovedFrom!.Value));
    }

    [Fact]
    public async Task A_popup_not_found_or_found_in_several_files_goes_to_the_planned_file()
    {
        var h = await HandoverAsync("src/loans/RenewDialog.tsx", false);
        UiContractSeed.DecideLayouts(h, Path.Combine(_root, "none"), Repo(("src/other.tsx", "export {}")));
        Assert.Equal("src/loans/RenewDialog.tsx", Placed(UiContractSeed.WithLayoutPlaces(h, Path.Combine(_root, "none"))));
        UiContractSeed.DecideLayouts(h, Path.Combine(_root, "many"), Repo(("src/a/RenewDialog.tsx", Dialog), ("src/b/RenewDialog.tsx", Dialog)));
        Assert.Equal("src/loans/RenewDialog.tsx", Placed(UiContractSeed.WithLayoutPlaces(h, Path.Combine(_root, "many"))));
    }

    [Fact]
    public async Task A_built_popup_with_a_helper_file_that_carries_its_ids_stays_where_it_is()
    {
        var h = await HandoverAsync("src/loans/RenewDialog.tsx", false);
        var popup = h.Ui.Single(s => s.Screen == "renew-dialog");
        using var spec = System.Text.Json.JsonDocument.Parse(popup.Spec.Text);
        var id = UiPageIds.placements(spec.RootElement).First().Item1;
        var helper = $"export const RenewDialogRow = () => <div data-ui-id=\"{id}\" />";
        Assert.True(UiPopupFiles.IsPopupFile(popup, "src/old/RenewDialogRow.tsx", helper));
        UiContractSeed.DecideLayouts(h, Path.Combine(_root, "helper"), Repo(("src/old/RenewDialog.tsx", Dialog), ("src/old/RenewDialogRow.tsx", helper)));
        Assert.Equal("src/old/RenewDialog.tsx", Placed(UiContractSeed.WithLayoutPlaces(h, Path.Combine(_root, "helper"))));
    }

    [Fact]
    public async Task A_popup_built_inside_its_page_file_is_not_found()
    {
        var h = await HandoverAsync("src/loans/RenewDialog.tsx", false);
        var pageFile = h.Ui[0].File;
        var repo = Repo((pageFile, "export const BordereauxList = () => null; function RenewDialog() { return null }\n// RenewDialog"));
        UiContractSeed.DecideLayouts(h, Path.Combine(_root, "in-page"), repo);
        Assert.Equal("src/loans/RenewDialog.tsx", Placed(UiContractSeed.WithLayoutPlaces(h, Path.Combine(_root, "in-page"))));
    }

    [Fact]
    public async Task A_popup_is_decided_against_the_repo_that_owns_its_file_not_the_Ui_repo()
    {
        // The popup file is planned in a third repo ("shared") that holds the dialog in an old file; the Ui repo checkout has nothing.
        var ui = Repo(("src/loans/LoanList.tsx", "export const LoanList = () => null"));
        var third = Repo(("src/old/RenewDialog.tsx", Dialog));
        var h = await HandoverAsync("lib/LoanDialogs.tsx", true);
        var seen = new List<string>();
        UiContractSeed.DecideLayouts(h, Path.Combine(_root, "third"), f => { seen.Add(f); return f.StartsWith("lib/") ? third : ui; });
        Assert.Equal(["lib/LoanDialogs.tsx"], seen);
        var layout = UiContractSeed.WithLayoutPlaces(h, Path.Combine(_root, "third")).Ui.Single(s => s.Screen == "renew-dialog").Layout!.Value;
        Assert.Equal(("lib/LoanDialogs.tsx", "src/old/RenewDialog.tsx"), (layout.Place!.Value, layout.MovedFrom!.Value));
        // read against the Ui repo alone (the old behaviour) the dialog is not found, so nothing would move
        UiContractSeed.DecideLayouts(h, Path.Combine(_root, "ui-only"), ui);
        Assert.Null(UiContractSeed.WithLayoutPlaces(h, Path.Combine(_root, "ui-only")).Ui.Single(s => s.Screen == "renew-dialog").Layout!.Value.MovedFrom);
    }

    [Fact]
    public async Task The_kept_decision_wins_on_resume_even_when_the_base_branch_changed()
    {
        var run = Path.Combine(_root, "resume");
        var h = await HandoverAsync("src/loans/RenewDialog.tsx", false);
        UiContractSeed.DecideLayouts(h, run, Repo(("src/old/RenewDialog.tsx", Dialog)));
        var again = UiContractSeed.DecideLayouts(h, run, Repo(("src/loans/RenewDialog.tsx", Dialog)));
        Assert.Equal("src/old/RenewDialog.tsx", again.Single().File);
        Assert.Equal("src/old/RenewDialog.tsx", Placed(UiContractSeed.WithLayoutPlaces(h, run)));
    }

    [Fact]
    public async Task A_run_folder_without_the_decision_and_a_handover_without_layout_behave_as_before()
    {
        var h = await HandoverAsync("src/loans/RenewDialog.tsx", false);
        Assert.Null(UiContractSeed.WithLayoutPlaces(h, Path.Combine(_root, "old-run")).Ui[1].Layout!.Value.Place);
        var plain = h.WithUi(FCore.ToList(h.Ui.Take(1)));
        Assert.Empty(UiContractSeed.DecideLayouts(plain, Path.Combine(_root, "plain"), Repo()));
        Assert.False(File.Exists(Path.Combine(_root, "plain", "ui-layout.json")));
        Assert.Same(plain, UiContractSeed.WithLayoutPlaces(plain, Path.Combine(_root, "plain")));
    }

    [Fact]
    public async Task The_planned_layout_survives_the_handover_copy_round_trip_and_a_page_has_none()
    {
        var h = await HandoverAsync("src/loans/RenewDialog.tsx", true);
        var back = FCore.ParseHandover(FCore.HandoverJson(h));
        Assert.Equal(("src/loans/RenewDialog.tsx", true), (back.Ui[1].Layout!.Value.File, back.Ui[1].Layout!.Value.Shared));
        Assert.True(back.Ui[0].Layout is null);
        Assert.DoesNotContain("\"layout\"", FCore.HandoverJson(h.WithUi(FCore.ToList(h.Ui.Take(1)))));
    }
}
