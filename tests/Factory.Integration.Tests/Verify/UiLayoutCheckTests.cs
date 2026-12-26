using Factory.Core;
using Factory.Integration.Tests.Support;
using Factory.S2;
using Microsoft.FSharp.Core;
using Xunit;

namespace Factory.Integration.Tests.Verify;

using Core = Factory.Core.Core;

/// Where a popup is built and what its file imports, judged against the file the run decided for it (library loans: LoanList, RenewDialog, FineDialog).
public sealed class UiLayoutCheckTests : IDisposable
{
    private readonly string _state = Directory.CreateTempSubdirectory("ui-layout-state").FullName;
    private readonly string _tree = Directory.CreateTempSubdirectory("ui-layout-tree").FullName;

    private const string Page = "src/loans/LoanList.tsx";
    private const string Renew = "src/loans/popups/RenewDialog.tsx";
    private const string Fine = "src/loans/popups/FineDialog.tsx";
    private const string PageSpec = """{"screen":"loans","component":"LoanList","slots":{"main":[{"id":"hdr","component":"PageHeader"}]}}""";
    private const string RenewSpec = """{"screen":"renew","component":"RenewDialog","slots":{"main":[{"id":"renew-ok","component":"Button"}]}}""";
    private const string FineSpec = """{"screen":"fine","component":"FineDialog","slots":{"main":[{"id":"fine-ok","component":"Button"}]}}""";
    private const string RenewGood = "import { Button } from \"@acme/ui\";\nexport const RenewDialog = () => <Button data-ui-id=\"renew-ok\" />;\n";
    private const string FineGood = "import { Button } from \"@acme/ui\";\nexport const FineDialog = () => <Button data-ui-id=\"fine-ok\" />;\n";
    private const string PageGood =
        "import { PageHeader } from \"@acme/ui\";\nimport { RenewDialog } from \"./popups/RenewDialog\";\nexport const LoanList = () => <><PageHeader data-ui-id=\"hdr\" /><RenewDialog /></>;\n";

    private static UiText Text(string text) => new("x.json", "00", text);

    private static UiScreen Screen(string name, string component, string file, string spec, string[] overlays, string? place, bool layout = true, string? moved = null) =>
        new(name, component, file, Text(spec), Text(""),
            Core.ToList(new[] { """{"name":"Button","import":"@acme/ui"}""", """{"name":"PageHeader","import":"@acme/ui"}""" }.Select(Text)),
            Core.ToList<Tuple<string, string>>([]), FSharpOption<string>.None, Core.ToList<UiHoldoutCase>([]), Core.ToList<string>([]), FSharpOption<string>.None,
            Core.ToList<UiPath>([]), Core.ToList(overlays), Core.ToList<UiText>([]), FSharpOption<string>.None, FSharpOption<UiMachineInfo>.None,
            layout ? FSharpOption<UiLayoutPlan>.Some(new UiLayoutPlan(place ?? "x", false, place is null ? FSharpOption<string>.None : FSharpOption<string>.Some(place), moved is null ? FSharpOption<string>.None : FSharpOption<string>.Some(moved)))
                   : FSharpOption<UiLayoutPlan>.None);

    private async Task<Handover> HandoverAsync(string? renewPlace = Renew, bool twoPopups = false, bool layout = true, string? moved = null)
    {
        var json = await HandoverInput.ResolveAsync(UiHandoverDir.Create(null).Dir, _state, default);
        var handover = Core.ParseHandover(await File.ReadAllTextAsync(json));
        var screens = new List<UiScreen>
        {
            Screen("loans", "LoanList", Page, PageSpec, twoPopups ? ["renew", "fine"] : ["renew"], null, layout: false),
            Screen("renew", "RenewDialog", "", RenewSpec, [], renewPlace, layout, moved),
        };
        if (twoPopups) screens.Add(Screen("fine", "FineDialog", "", FineSpec, [], Fine, layout));
        return handover.WithCodeAreas("src/**").WithUi(Core.ToList(screens));
    }

    private void Write(string rel, string text)
    {
        var p = Path.Combine(_tree, rel);
        Directory.CreateDirectory(Path.GetDirectoryName(p)!);
        File.WriteAllText(p, text);
    }

    private static PlannedTask Task(string id, string[] writes, string[]? after = null) =>
        new(TaskId.NewTaskId(id), "title", "instructions", Core.ToList<ElementId>([]), Core.ToList(writes.Select(Plans.Pattern)), Core.ToList<PathPattern>([]),
            Core.ToList((after ?? []).Select(TaskId.NewTaskId)), Core.ToList<DecisionId>([]), Core.ToList<VerifyEntry>([]), FSharpOption<string>.None);

    private static List<PageFinding> LayoutOnly(IEnumerable<(UiScreen? Screen, PageFinding Finding)> found) =>
        found.Select(f => f.Finding).Where(f => PageRuleModule.isLayout(f.Rule)).ToList();

    private List<PageFinding> PageTask(Handover h, string[]? writes = null)
    {
        var popupTask = Task("T-001", ["src/loans/popups/**"]);
        var pageTask = Task("T-002", writes ?? [Page], ["T-001"]);
        return LayoutOnly(UiPageStatic.TaskFindings(h, pageTask, Core.ToList([popupTask, pageTask]), _tree));
    }

    private List<PageFinding> PopupTask(Handover h, string[]? writes = null)
    {
        var popupTask = Task("T-001", writes ?? ["src/loans/popups/**"]);
        var pageTask = Task("T-002", [Page], ["T-001"]);
        return LayoutOnly(UiPageStatic.TaskFindings(h, popupTask, Core.ToList([popupTask, pageTask]), _tree, [Renew]));
    }

    private List<PageFinding> Integration(Handover h) =>
        UiPageStatic.Findings(h, h.Ui.First(s => s.Screen == "loans"), _tree)!.Where(f => PageRuleModule.isLayout(f.Rule)).ToList();

    [Fact]
    public async Task A_good_build_has_no_layout_finding_in_any_of_the_three_places()
    {
        var h = await HandoverAsync();
        Assert.True(PopupTasks.writable(h, Renew));
        Write(Page, PageGood); Write(Renew, RenewGood);
        Assert.Empty(PageTask(h)); Assert.Empty(PopupTask(h)); Assert.Empty(Integration(h));
    }

    [Fact]
    public async Task In_a_split_project_another_repos_task_with_the_same_paths_does_not_answer_for_the_popup()
    {
        static ElementSpec El(string id, string repo, string area) =>
            new(ElementId.NewElementId(id), id, Core.ToList([Plans.Pattern(area)]), RiskLevel.Low, true, FSharpOption<string>.Some(repo),
                FSharpOption<string>.None, Core.ToList<ElementGap>([]), FSharpOption<string>.None);
        var h = (await HandoverAsync()).WithElements(El("E-WEB", "Web", "src/loans/**"), El("E-API", "Api", "src/**"));
        PlannedTask In(string element, string write)
        {
            var t = Task("T-001", [write]);
            return new(t.Id, t.Title, t.Instructions, Core.ToList([ElementId.NewElementId(element)]), t.Writes, t.TestWrites, t.DependsOn, t.Covers, t.Verify, t.Unit);
        }
        Assert.Empty(UiLayoutCheck.ForTask(h, In("E-API", "src/**"), _tree));
        Assert.Equal("popup-missing", Assert.Single(UiLayoutCheck.ForTask(h, In("E-WEB", "src/loans/**"), _tree)).Rule);
    }

    [Fact]
    public async Task A_popup_file_that_is_not_there_is_missing_in_its_own_task_the_page_task_and_integration()
    {
        var h = await HandoverAsync();
        Write(Page, PageGood);
        foreach (var found in new[] { PageTask(h), PopupTask(h), Integration(h) })
        {
            var f = Assert.Single(found);
            Assert.Equal("popup-missing", f.Rule);
            Assert.Equal(Renew, f.File);
            Assert.Contains("does not exist", f.Detail);
        }
    }

    [Fact]
    public async Task A_popup_file_that_exports_something_else_is_missing_but_every_readable_export_form_is_fine()
    {
        var h = await HandoverAsync();
        Write(Page, PageGood);
        Write(Renew, "import { Button } from \"@acme/ui\";\nexport const Other = () => <Button data-ui-id=\"renew-ok\" />;\n");
        var f = Assert.Single(PopupTask(h));
        Assert.Equal("popup-missing", f.Rule);
        Assert.Contains("does not export RenewDialog", f.Detail);
        foreach (var ok in new[] { "export default function RenewDialog() { return null; }", "function RenewDialog() { return null; }\nexport { RenewDialog };",
                     "const R = () => null;\nexport { R as RenewDialog };", "export * from \"./impl\";", "export { RenewDialog } from \"./impl\";" })
        {
            Write(Renew, ok);
            Assert.Empty(PopupTask(h));
        }
    }

    [Fact]
    public async Task A_popup_that_imports_the_page_is_reported_directly_and_through_a_helper_with_the_file_that_holds_the_import()
    {
        var h = await HandoverAsync();
        Write(Page, PageGood);
        Write(Renew, "import { LoanList } from \"../LoanList\";\n" + RenewGood);
        var direct = Assert.Single(PopupTask(h));
        Assert.Equal("popup-imports-page", direct.Rule);
        Assert.Equal(Renew, direct.File);

        Write(Renew, "import { helper } from \"./helper\";\n" + RenewGood);
        Write("src/loans/popups/helper.ts", "import { LoanList } from \"../LoanList\";\nexport const helper = LoanList;\n");
        var viaHelper = Assert.Single(PopupTask(h));
        Assert.Equal("popup-imports-page", viaHelper.Rule);
        Assert.Equal("src/loans/popups/helper.ts", viaHelper.File);
        Assert.Contains("through", viaHelper.Detail);
        Assert.Equal("src/loans/popups/helper.ts", Assert.Single(PageTask(h)).File);
        Assert.Equal("src/loans/popups/helper.ts", Assert.Single(Integration(h)).File);
    }

    [Fact]
    public async Task A_type_only_import_of_the_page_counts_and_an_import_of_an_alias_is_silent()
    {
        var h = await HandoverAsync();
        Write(Page, PageGood);
        Write(Renew, "import type { LoanRow } from \"../LoanList\";\n" + RenewGood);
        Assert.Equal("popup-imports-page", Assert.Single(PopupTask(h)).Rule);

        Write(Renew, "import { x } from \"@/shared/x\";\nimport { y } from \"./nowhere\";\n" + RenewGood);
        Assert.Empty(PopupTask(h));
    }

    [Fact]
    public async Task A_popup_that_imports_another_popups_file_is_reported_with_the_file_that_holds_the_import()
    {
        var h = await HandoverAsync(twoPopups: true);
        Write(Page, PageGood); Write(Fine, FineGood);
        Write(Renew, "import { FineDialog } from \"./FineDialog\";\n" + RenewGood);
        var f = Assert.Single(PopupTask(h));
        Assert.Equal("popup-imports-popup", f.Rule);
        Assert.Equal(Renew, f.File);
        Assert.Contains(Fine, f.Detail);
        // the fine popup's own task is not asked about the renew popup it does not write
        Assert.Empty(PopupTask(h, [Fine]));
        Assert.Single(Integration(h), x => x.Rule == "popup-imports-popup");
    }

    [Fact]
    public async Task A_popup_built_inside_the_page_is_misplaced_in_the_page_and_not_also_missing()
    {
        var h = await HandoverAsync();
        Write(Page, "import { PageHeader, Button } from \"@acme/ui\";\nconst RenewDialog = () => <Button data-ui-id=\"renew-ok\" />;\n"
            + "export const LoanList = () => <><PageHeader data-ui-id=\"hdr\" /><RenewDialog /></>;\n");
        foreach (var found in new[] { PageTask(h), Integration(h) })
        {
            var f = Assert.Single(found);
            Assert.Equal("popup-misplaced", f.Rule);
            Assert.Equal(Page, f.File);
        }
        // the popup's own task cannot know: it sees the missing file
        Assert.Equal("popup-missing", Assert.Single(PopupTask(h)).Rule);
    }

    [Fact]
    public async Task A_popup_built_in_another_file_the_page_imports_is_misplaced_there()
    {
        var h = await HandoverAsync();
        Write(Page, "import { PageHeader } from \"@acme/ui\";\nimport { RenewDialog } from \"./other/RenewDialog\";\nexport const LoanList = () => <><PageHeader data-ui-id=\"hdr\" /><RenewDialog /></>;\n");
        Write("src/loans/other/RenewDialog.tsx", RenewGood);
        var f = Assert.Single(PageTask(h));
        Assert.Equal("popup-misplaced", f.Rule);
        Assert.Equal("src/loans/other/RenewDialog.tsx", f.File);
    }

    [Fact]
    public async Task A_page_that_only_imports_and_uses_the_component_and_a_helper_beside_the_popup_are_not_misplaced()
    {
        var h = await HandoverAsync();
        Write(Page, PageGood); Write(Renew, RenewGood);
        Write("src/loans/popups/RenewForm.tsx", "import { Button } from \"@acme/ui\";\nexport const RenewForm = () => <Button data-ui-id=\"renew-ok\" />;\n");
        Assert.Empty(PageTask(h));
        Assert.Empty(Integration(h));
        // a thin re-export at the place is unreadable, not missing
        Write(Renew, "export { RenewDialog } from \"./impl\";\n");
        Assert.Empty(PopupTask(h));
    }

    [Fact]
    public async Task Old_handovers_unplaced_popups_files_no_task_may_write_and_test_files_stay_silent()
    {
        var old = await HandoverAsync(layout: false);
        Write(Page, PageGood);
        Assert.Empty(PageTask(old)); Assert.Empty(PopupTask(old)); Assert.Empty(Integration(old));
        Assert.False(UiLayoutCheck.HasPlaces(old));

        var unplaced = await HandoverAsync(renewPlace: null);
        Assert.Empty(PageTask(unplaced)); Assert.Empty(Integration(unplaced));

        var outside = await HandoverAsync("vendor/lib/RenewDialog.tsx");
        Assert.False(PopupTasks.writable(outside, "vendor/lib/RenewDialog.tsx"));
        Assert.Empty(PageTask(outside)); Assert.Empty(Integration(outside));

        var test = await HandoverAsync("src/loans/popups/RenewDialog.test.tsx");
        Assert.Empty(PageTask(test)); Assert.Empty(Integration(test));
    }

    [Fact]
    public async Task Two_popups_sharing_one_component_and_place_are_not_an_import_fault_and_each_task_judges_only_its_own_popup()
    {
        var h = await HandoverAsync(twoPopups: true);
        Write(Page, PageGood); Write(Renew, RenewGood); Write(Fine, FineGood);
        Assert.Empty(Integration(h));

        var json = await HandoverInput.ResolveAsync(UiHandoverDir.Create(null).Dir, _state, default);
        var shared = Core.ParseHandover(await File.ReadAllTextAsync(json)).WithCodeAreas("src/**").WithUi(Core.ToList(new[]
        {
            Screen("loans", "LoanList", Page, PageSpec, ["renew", "renew2"], null, layout: false),
            Screen("renew", "RenewDialog", "", RenewSpec, [], Renew),
            Screen("renew2", "RenewDialog", "", RenewSpec, [], Renew),
        }));
        Assert.Empty(Integration(shared));
        Write(Renew, "export const Other = 1;\n");
        Assert.Single(Integration(shared)); // one finding naming both popups, not two
        Assert.Contains("'renew', 'renew2'", Integration(shared)[0].Detail);
    }

    [Fact]
    public async Task A_task_that_writes_both_the_page_and_the_popup_file_is_told_each_fault_once()
    {
        var h = await HandoverAsync();
        Write(Page, PageGood);
        Write(Renew, "import { LoanList } from \"../LoanList\";\n" + RenewGood);
        var both = Task("T-001", ["src/loans/**"]);
        var found = LayoutOnly(UiPageStatic.TaskFindings(h, both, Core.ToList([both]), _tree, [Renew, Page]));
        Assert.Equal("popup-imports-page", Assert.Single(found).Rule);
    }

    [Fact]
    public async Task The_brief_rules_are_in_the_owner_feedback_only_for_a_handover_with_places()
    {
        Assert.Contains(PageRuleModule.line(PageRule.PopupImportsPage), PageRuleModule.section(true));
        Assert.DoesNotContain(PageRuleModule.line(PageRule.PopupImportsPage), PageRuleModule.section(false));
        Assert.True(UiLayoutCheck.HasPlaces(await HandoverAsync()));
    }

    public void Dispose() { Directory.Delete(_state, true); Directory.Delete(_tree, true); }

    private const string OldRenew = "src/loans/old/RenewDialog.tsx";

    [Fact]
    public async Task A_moved_popup_still_declared_in_its_old_file_is_misplaced_there_even_when_the_new_file_is_good()
    {
        var h = await HandoverAsync(moved: OldRenew);
        Write(Page, PageGood); Write(Renew, RenewGood); Write(OldRenew, RenewGood);
        foreach (var found in new[] { PopupTask(h), PageTask(h), Integration(h) })
        {
            var f = Assert.Single(found);
            Assert.Equal(("popup-misplaced", OldRenew), (f.Rule, f.File));
        }
    }

    [Fact]
    public async Task A_moved_popups_old_file_that_is_gone_or_only_re_exports_the_new_one_is_fine()
    {
        var h = await HandoverAsync(moved: OldRenew);
        Write(Page, PageGood); Write(Renew, RenewGood);
        Assert.Empty(PopupTask(h)); Assert.Empty(PageTask(h)); Assert.Empty(Integration(h));
        Write(OldRenew, "export { RenewDialog } from \"../popups/RenewDialog\";\n");
        Assert.Empty(PopupTask(h)); Assert.Empty(PageTask(h)); Assert.Empty(Integration(h));
    }

    [Fact]
    public async Task A_moved_popups_old_file_stays_silent_when_it_is_a_test_or_not_writable_and_is_not_reported_twice()
    {
        var test = "src/loans/old/RenewDialog.test.tsx";
        Write(Page, PageGood); Write(Renew, RenewGood); Write(test, RenewGood);
        Assert.Empty(PopupTask(await HandoverAsync(moved: test)));
        Write("legacy/RenewDialog.tsx", RenewGood);
        Assert.Empty(PopupTask(await HandoverAsync(moved: "legacy/RenewDialog.tsx")));
        Write(OldRenew, RenewGood);
        // new file missing and the old one holds the popup: the existing rule reports it once, with that file
        File.Delete(Path.Combine(_tree, Renew));
        Write(Page, PageGood.Replace("./popups/RenewDialog", "./old/RenewDialog"));
        var f = Assert.Single(PageTask(await HandoverAsync(moved: OldRenew)));
        Assert.Equal(("popup-misplaced", OldRenew), (f.Rule, f.File));
    }
}
