using Factory.Core;
using Factory.Integration.Tests.Support;
using Factory.S2;
using Xunit;

namespace Factory.Integration.Tests.Verify;

using Core = Factory.Core.Core;

/// The page rules judged in the task that writes a popup file, with the file named in the finding (no browser, no docker).
public sealed class UiPopupTaskCheckTests : IDisposable
{
    private readonly string _state = Directory.CreateTempSubdirectory("ui-popuptask-state").FullName;
    private readonly string _tree = Directory.CreateTempSubdirectory("ui-popuptask-tree").FullName;

    private const string PageSpec = """{"screen":"orders","component":"OrdersGrid","slots":{"main":[{"id":"hdr","component":"PageHeader"}]}}""";
    private const string TagSpec = """{"screen":"tag-delete","component":"DeleteTagConfirm","slots":{"main":[{"id":"confirm","component":"Button"}]}}""";
    private const string Popup = "src/components/dialogs/DeleteTagConfirm.tsx";
    private const string Good = "import { Button } from \"@acme/ui\";\nexport const DeleteTagConfirm = () => <Button data-ui-id=\"confirm\" />;\n";
    private const string Backdrop =
        "import { Button } from \"@acme/ui\";\nexport const DeleteTagConfirm = () => (\n  <div style={{ position: \"fixed\", background: \"rgba(0,0,0,.4)\" }}>\n    <Button data-ui-id=\"confirm\" />\n  </div>\n);\n";
    private const string ModalManifest = """{"name":"Modal","import":"@acme/ui","provides":["modal"]}""";

    private static UiText Text(string text) => new("x.json", "00", text);

    private static UiScreen Screen(string name, string component, string file, string spec, string[] overlays, string[] modal, params string[] manifests) =>
        new(name, component, file, Text(spec), Text(""), Core.ToList(manifests.Select(Text)), Core.ToList<Tuple<string, string>>([]), Microsoft.FSharp.Core.FSharpOption<string>.None,
            Core.ToList<UiHoldoutCase>([]), Core.ToList<string>([]), Microsoft.FSharp.Core.FSharpOption<string>.None, Core.ToList<UiPath>([]), Core.ToList(overlays),
            Core.ToList(modal.Select(Text)), Microsoft.FSharp.Core.FSharpOption<string>.None, Microsoft.FSharp.Core.FSharpOption<Factory.Core.UiMachineInfo>.None, Microsoft.FSharp.Core.FSharpOption<Factory.Core.UiLayoutPlan>.None);

    private async Task<Handover> HandoverAsync(params string[] modal)
    {
        var json = await HandoverInput.ResolveAsync(UiHandoverDir.Create(null).Dir, _state, default);
        var handover = Core.ParseHandover(await File.ReadAllTextAsync(json));
        const string Button = """{"name":"Button","import":"@acme/ui"}""";
        const string Header = """{"name":"PageHeader","import":"@acme/ui"}""";
        return handover.WithUi(Core.ToList(new[]
        {
            Screen("orders", "OrdersGrid", "src/OrdersGrid.tsx", PageSpec, ["tag-delete"], [], Header, Button),
            Screen("tag-delete", "DeleteTagConfirm", "", TagSpec, [], modal, Button),
        }));
    }

    private void Write(string rel, string text)
    {
        var p = Path.Combine(_tree, rel);
        Directory.CreateDirectory(Path.GetDirectoryName(p)!);
        File.WriteAllText(p, text);
    }

    private static PlannedTask Task(string id, string[] writes, string[]? tests = null, string[]? after = null) =>
        new(TaskId.NewTaskId(id), "title", "instructions", Core.ToList<ElementId>([]), Core.ToList(writes.Select(Plans.Pattern)), Core.ToList((tests ?? []).Select(Plans.Pattern)),
            Core.ToList((after ?? []).Select(TaskId.NewTaskId)), Core.ToList<DecisionId>([]), Core.ToList<VerifyEntry>([]), Microsoft.FSharp.Core.FSharpOption<string>.None);

    [Fact]
    public async Task A_popup_task_is_told_which_file_has_the_hand_written_backdrop_and_on_which_line()
    {
        var h = await HandoverAsync();
        Write(Popup, Backdrop);
        var task = Task("T-002", ["src/components/**"]);

        var o = UiPageStatic.TaskOutcome(h, task, Core.ToList([task]), _tree, [Popup]);

        Assert.NotNull(o);
        Assert.Equal("ui page code", o!.Name);
        Assert.Contains($"Popup file {Popup} does not follow the page rules", o.OutputTail);
        Assert.Contains($"inline-style: {Popup}:3:", o.OutputTail);
        Assert.Contains($"raw-value: {Popup}:3:", o.OutputTail);
    }

    [Fact]
    public async Task A_popup_that_follows_the_rules_and_files_the_task_did_not_write_are_not_blamed()
    {
        var h = await HandoverAsync();
        Write(Popup, Good);
        var task = Task("T-002", ["src/components/**"]);
        Assert.Null(UiPageStatic.TaskOutcome(h, task, Core.ToList([task]), _tree, [Popup]));

        Write(Popup, Backdrop);
        Assert.Null(UiPageStatic.TaskOutcome(h, task, Core.ToList([task]), _tree, []));
        Assert.Null(UiPageStatic.TaskOutcome(h, task, Core.ToList([task]), _tree));
    }

    [Fact]
    public async Task Test_files_mocks_kits_unrelated_components_and_files_outside_the_task_scope_are_not_judged()
    {
        var h = await HandoverAsync();
        string[] files =
        [
            "src/components/dialogs/DeleteTagConfirm.test.tsx", "src/components/__mocks__/DeleteTagConfirm.tsx", "src/kit/DeleteTagConfirm.tsx",
            "src/components/other/Unrelated.tsx", "src/outside/DeleteTagConfirm.tsx",
        ];
        foreach (var f in files) Write(f, Backdrop.Replace("data-ui-id=\"confirm\"", f.Contains("Unrelated") ? "data-ui-id=\"nothing\"" : "data-ui-id=\"confirm\""));
        var task = Task("T-002", ["src/components/**", "src/kit/**"]);
        Assert.Null(UiPageStatic.TaskOutcome(h, task, Core.ToList([task]), _tree, files));
    }

    [Fact]
    public async Task A_popup_file_the_page_check_already_judges_is_reported_once_by_the_page_task_only()
    {
        var h = await HandoverAsync();
        Write("src/OrdersGrid.tsx", "import { PageHeader } from \"@acme/ui\";\nimport { DeleteTagConfirm } from \"./components/dialogs/DeleteTagConfirm\";\nexport const OrdersGrid = () => <PageHeader data-ui-id=\"hdr\" />;\n");
        Write(Popup, Backdrop);
        var popupTask = Task("T-002", ["src/components/**"]);
        var pageTask = Task("T-004", ["src/OrdersGrid*", "src/components/**"], after: ["T-002"]);
        var plan = Core.ToList([popupTask, pageTask]);

        var found = UiPageStatic.TaskFindings(h, pageTask, plan, _tree, [Popup, "src/OrdersGrid.tsx"]);

        Assert.All(found.Where(f => f.Finding.Rule == "inline-style"), f => Assert.Equal(Popup, f.Finding.File));
        Assert.Single(found, f => f.Finding.Rule == "inline-style");
        Assert.NotNull(found.First(f => f.Finding.Rule == "inline-style").Screen);
        // the popup's own task still judges it (it is not the page's writer)
        Assert.Single(UiPageStatic.TaskFindings(h, popupTask, plan, _tree, [Popup]), f => f.Finding.Rule == "inline-style");
    }

    [Fact]
    public async Task A_modal_manifest_counts_as_catalogued_for_the_popup()
    {
        var withoutProvider = await HandoverAsync();
        var withProvider = await HandoverAsync(ModalManifest);
        const string Code = "import { Modal } from \"@acme/ui\";\nimport { Button } from \"@acme/ui\";\nexport const DeleteTagConfirm = () => <Modal><Button data-ui-id=\"confirm\" /></Modal>;\n";
        Write(Popup, Code);
        var task = Task("T-002", ["src/components/**"]);

        Assert.NotNull(UiPageStatic.TaskOutcome(withoutProvider, task, Core.ToList([task]), _tree, [Popup]));
        Assert.Null(UiPageStatic.TaskOutcome(withProvider, task, Core.ToList([task]), _tree, [Popup]));
    }

    [Fact]
    public void A_per_file_finding_without_a_line_still_names_the_file()
    {
        var f = UiPageFindings.OfFile("src/A.tsx", "import { X } from \"./mock-ui\";\nexport const A = () => <X />;\n", ["""{"name":"X","import":"@acme/ui"}"""]);
        Assert.NotEmpty(f);
        Assert.All(f, x => Assert.Equal("src/A.tsx", x.File));
        Assert.All(f, x => Assert.StartsWith(x.Rule + ": src/A.tsx", x.ToString()));
    }

    public void Dispose() { Directory.Delete(_state, true); Directory.Delete(_tree, true); }
}
