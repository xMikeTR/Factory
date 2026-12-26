using System.Text.Json;
using Factory.Core;
using Factory.Harness;
using Factory.Integration.Tests.Support;
using Factory.S2;
using Factory.S2.Verify;
using Xunit;

namespace Factory.Integration.Tests.Verify;

using Core = Factory.Core.Core;

/// The static page check with popups, no browser and no docker: a page that follows the brief passes, a wrong import fails in the page
/// task's own verify, and only the task that writes the page is blamed at integration.
public sealed class UiPopupPageStaticTests : IDisposable
{
    private readonly string _state = Directory.CreateTempSubdirectory("ui-popup-state").FullName;
    private readonly string _tree = Directory.CreateTempSubdirectory("ui-popup-tree").FullName;

    private const string PageSpec = """{"screen":"orders","component":"OrdersPage","slots":{"main":[{"id":"hdr","component":"PageHeader"},{"id":"add","component":"Button"}]}}""";
    private const string EditSpec = """{"screen":"orders-edit","component":"EditDialog","slots":{"main":[{"id":"name","component":"TextField"},{"id":"cancel","component":"Button"}]}}""";
    private const string RemoveSpec = """{"screen":"orders-remove","component":"RemoveDialog","slots":{"main":[{"id":"confirm","component":"Button"},{"id":"cancel","component":"Button"}]}}""";
    private const string Head = "import { PageHeader, Button, TextField } from \"@acme/ui\";\n";
    private const string Page = "export function OrdersPage() { return <div><PageHeader data-ui-id=\"hdr\" /><Button data-ui-id=\"add\" /></div>; }\n";
    private const string Edit = "function EditDialog() { return <div><TextField data-ui-id=\"name\" /><Button data-ui-id=\"cancel\" /></div>; }\n";
    private const string Remove = "function RemoveDialog() { return <div><Button data-ui-id=\"confirm\" /><Button data-ui-id=\"cancel\" /></div>; }\n";

    private static UiText Text(string path, string text) => new(path, "00", text);

    private static UiScreen Screen(string name, string component, string file, string spec, params string[] overlays) =>
        new(name, component, file, Text(name + ".json", spec), Text("t.tsx", ""),
            Core.ToList(new[] { """{"name":"PageHeader","import":"@acme/ui"}""", """{"name":"Button","import":"@acme/ui"}""", """{"name":"TextField","import":"@acme/ui"}""" }.Select(m => Text("m.json", m))),
            Core.ToList<Tuple<string, string>>([]), Microsoft.FSharp.Core.FSharpOption<string>.None, Core.ToList<UiHoldoutCase>([]), Core.ToList<string>([]),
            Microsoft.FSharp.Core.FSharpOption<string>.None, Core.ToList<UiPath>([]), Core.ToList(overlays), Core.ToList<UiText>([]), Microsoft.FSharp.Core.FSharpOption<string>.None, Microsoft.FSharp.Core.FSharpOption<Factory.Core.UiMachineInfo>.None, Microsoft.FSharp.Core.FSharpOption<Factory.Core.UiLayoutPlan>.None);

    private async Task<Handover> HandoverAsync()
    {
        var h = UiHandoverDir.Create(null);
        var json = await HandoverInput.ResolveAsync(h.Dir, _state, default);
        var handover = Core.ParseHandover(await File.ReadAllTextAsync(json));
        return handover.WithUi(Core.ToList(new[]
        {
            Screen("orders", "OrdersPage", "src/OrdersPage.tsx", PageSpec, "orders-edit", "orders-remove"),
            Screen("orders-edit", "EditDialog", "src/OrdersPage.tsx", EditSpec),
            Screen("orders-remove", "RemoveDialog", "src/OrdersPage.tsx", RemoveSpec),
        }));
    }

    private void Write(string rel, string text)
    {
        var p = Path.Combine(_tree, rel);
        Directory.CreateDirectory(Path.GetDirectoryName(p)!);
        File.WriteAllText(p, text);
    }

    private static PlannedTask Task(string id, string path, string[]? after = null, params string[] elements) =>
        new(TaskId.NewTaskId(id), "title", "instructions", Core.ToList(elements.Select(ElementId.NewElementId)), Core.ToList([Plans.Pattern(path)]), Core.ToList<PathPattern>([]),
            Core.ToList((after ?? []).Select(TaskId.NewTaskId)), Core.ToList<DecisionId>([]), Core.ToList<VerifyEntry>([]), Microsoft.FSharp.Core.FSharpOption<string>.None);

    [Fact]
    public async Task A_page_that_follows_the_brief_has_no_findings_with_the_popups_in_its_file()
    {
        var h = await HandoverAsync();
        Write("src/OrdersPage.tsx", Head + Edit + Remove + Page);
        Assert.Empty(UiPageStatic.Problems(h, h.Ui.First(), _tree)!);
    }

    [Fact]
    public async Task A_page_that_follows_the_brief_has_no_findings_with_the_popups_in_files_it_imports()
    {
        var h = await HandoverAsync();
        Write("src/OrdersPage.tsx", Head + "import { EditDialog } from \"./popups/EditDialog\";\nimport { RemoveDialog } from \"./popups/RemoveDialog\";\n" + Page);
        Write("src/popups/EditDialog.tsx", Head + "export " + Edit);
        Write("src/popups/RemoveDialog.tsx", Head + "export " + Remove);
        Assert.Empty(UiPageStatic.Problems(h, h.Ui.First(), _tree)!);
    }

    [Fact]
    public async Task A_page_task_with_a_wrong_import_fails_its_own_verify_with_the_findings()
    {
        var h = await HandoverAsync();
        Write("src/OrdersPage.tsx", Head.Replace("\"@acme/ui\"", "\"./mock-ui\"") + Edit + Remove + Page);
        var task = Task("T-1", "src/OrdersPage.tsx");

        var o = UiPageStatic.TaskOutcome(h, task, Core.ToList([task]), _tree);
        Assert.NotNull(o);
        Assert.Equal("ui page code", o!.Name);
        Assert.Equal(1, o.ExitCode);
        Assert.Contains("import", o.OutputTail);
        Assert.Contains("mock-ui", o.OutputTail);
    }

    [Fact]
    public async Task A_page_task_that_follows_the_brief_passes_its_own_verify()
    {
        var h = await HandoverAsync();
        Write("src/OrdersPage.tsx", Head + Edit + Remove + Page);
        var task = Task("T-1", "src/OrdersPage.tsx");
        Assert.Null(UiPageStatic.TaskOutcome(h, task, Core.ToList([task]), _tree));
    }

    [Fact]
    public async Task Tasks_that_do_not_write_the_page_and_earlier_writers_of_it_are_not_checked()
    {
        var h = await HandoverAsync();
        Write("src/OrdersPage.tsx", Head.Replace("\"@acme/ui\"", "\"./mock-ui\"") + Edit + Remove + Page);
        var other = Task("T-1", "src/util/**");
        var first = Task("T-2", "src/OrdersPage.tsx");
        var last = Task("T-3", "src/OrdersPage.tsx", ["T-2"]);
        var plan = Core.ToList([other, first, last]);

        Assert.Null(UiPageStatic.TaskOutcome(h, other, plan, _tree));
        Assert.Null(UiPageStatic.TaskOutcome(h, first, plan, _tree));
        Assert.NotNull(UiPageStatic.TaskOutcome(h, last, plan, _tree));
    }

    [Fact]
    public void The_explainer_names_the_findings_the_blamed_task_and_what_was_not_run()
    {
        var t0 = DateTimeOffset.FromUnixTimeMilliseconds(1_797_948_454_000);
        LedgerEvent At(int s, LedgerEvent e) => e with { Ts = t0.AddSeconds(s), TraceId = null };
        var rows = new[]
        {
            At(0, new("r1", "S2", "start", LedgerKinds.RunStarted)),
            At(1, new("r1", "S2", "integration_verify", LedgerKinds.UiCheckFailed, TaskId: "T-1", Outcome: "failed",
                Payload: JsonSerializer.Serialize(new { screen = "orders", kind = "code", detail = "import: Button is imported from ./mock-ui" }))),
            At(2, new("r1", "S2", "ui", LedgerKinds.Verify, Outcome: "failed",
                Payload: JsonSerializer.Serialize(new { name = "ui:orders", ExitCode = 1, kinds = new[] { "code" }, skipped = new[] { "request" } }))),
            At(3, new("r1", "S2", "finalize", LedgerKinds.Run, Outcome: "integration_failed",
                Payload: JsonSerializer.Serialize(new { RunId = "r1", Status = "integration_failed", Detail = "x" }))),
        };
        var e = RunExplainer.Explain(rows);
        Assert.Contains(e.Evidence, l => l.Contains("import: Button is imported from ./mock-ui"));
        Assert.Contains(e.Evidence, l => l.Contains("blamed: T-1"));
        Assert.Contains(e.Evidence, l => l.Contains("not run: the request check"));
    }

    public void Dispose() { Directory.Delete(_state, true); Directory.Delete(_tree, true); }
}
