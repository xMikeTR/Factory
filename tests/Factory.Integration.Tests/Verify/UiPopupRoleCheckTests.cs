using Factory.Core;
using Factory.Integration.Tests.Support;
using Factory.S2;
using Xunit;

namespace Factory.Integration.Tests.Verify;

using Core = Factory.Core.Core;

/// The popup's own task fails early when the popup's outermost element has no role for its mode (no browser, no docker).
public sealed class UiPopupRoleCheckTests : IDisposable
{
    private readonly string _state = Directory.CreateTempSubdirectory("ui-popuprole-state").FullName;
    private readonly string _tree = Directory.CreateTempSubdirectory("ui-popuprole-tree").FullName;

    private const string PageSpec = """{"screen":"invoices","component":"InvoiceList","slots":{"main":[{"id":"hdr","component":"PageHeader"}]}}""";
    private const string ModalSpec = """{"screen":"invoice-delete","component":"DeleteInvoiceConfirm","host":{"mode":"modal"},"slots":{"main":[{"id":"confirm","component":"Button"}]}}""";
    private const string MenuSpec = """{"screen":"status-menu","component":"StatusMenu","host":{"mode":"anchored"},"slots":{"main":[{"id":"pick","component":"Button"}]}}""";
    private const string ModalFile = "src/components/DeleteInvoiceConfirm.tsx";
    private const string MenuFile = "src/components/StatusMenu.tsx";

    private static UiText Text(string text) => new("x.json", "00", text);

    private static UiScreen Screen(string name, string component, string file, string spec, string[] overlays, params string[] manifests) =>
        new(name, component, file, Text(spec), Text(""), Core.ToList(manifests.Select(Text)), Core.ToList<Tuple<string, string>>([]), Microsoft.FSharp.Core.FSharpOption<string>.None,
            Core.ToList<UiHoldoutCase>([]), Core.ToList<string>([]), Microsoft.FSharp.Core.FSharpOption<string>.None, Core.ToList<UiPath>([]), Core.ToList(overlays),
            Core.ToList<UiText>([]), Microsoft.FSharp.Core.FSharpOption<string>.None, Microsoft.FSharp.Core.FSharpOption<Factory.Core.UiMachineInfo>.None, Microsoft.FSharp.Core.FSharpOption<Factory.Core.UiLayoutPlan>.None);

    private static UiScreen Modal(params string[] manifests) => Screen("invoice-delete", "DeleteInvoiceConfirm", "", ModalSpec, [], manifests);
    private static UiScreen Menu() => Screen("status-menu", "StatusMenu", "", MenuSpec, []);

    private void Write(string rel, string text)
    {
        var p = Path.Combine(_tree, rel);
        Directory.CreateDirectory(Path.GetDirectoryName(p)!);
        File.WriteAllText(p, text);
    }

    private static PlannedTask Task(string id, string[] writes) =>
        new(TaskId.NewTaskId(id), "title", "instructions", Core.ToList<ElementId>([]), Core.ToList(writes.Select(Plans.Pattern)), Core.ToList<PathPattern>([]),
            Core.ToList<TaskId>([]), Core.ToList<DecisionId>([]), Core.ToList<VerifyEntry>([]), Microsoft.FSharp.Core.FSharpOption<string>.None);

    private async Task<List<(UiScreen?, PageFinding)>> FindingsAsync(string file, string code)
    {
        var json = await HandoverInput.ResolveAsync(UiHandoverDir.Create(null).Dir, _state, default);
        var h = Core.ParseHandover(await File.ReadAllTextAsync(json)).WithUi(Core.ToList(new[]
        {
            Screen("invoices", "InvoiceList", "src/InvoiceList.tsx", PageSpec, ["invoice-delete", "status-menu"]),
            Screen("invoice-delete", "DeleteInvoiceConfirm", "", ModalSpec, [], """{"name":"Button","import":"@acme/ui"}"""),
            Screen("status-menu", "StatusMenu", "", MenuSpec, [], """{"name":"Button","import":"@acme/ui"}"""),
        }));
        Write(file, code);
        var task = Task("T-002", ["src/components/**"]);
        return UiPopupFiles.Findings(h, task, [file], _tree, new HashSet<string>());
    }

    [Fact]
    public async Task A_modal_popup_file_without_a_dialog_role_fails_naming_popup_file_and_role()
    {
        var f = await FindingsAsync(ModalFile, "import { Button } from \"@acme/ui\";\nexport const DeleteInvoiceConfirm = () => <div><Button data-ui-id=\"confirm\" /></div>;\n");
        var role = Assert.Single(f, x => x.Item2.Rule == "popup-role").Item2;
        Assert.Equal(ModalFile, role.File);
        Assert.Contains("'invoice-delete'", role.Detail);
        Assert.Contains("role=\"dialog\"", role.Detail);
    }

    [Fact]
    public async Task A_popup_file_with_its_own_role_passes()
    {
        var f = await FindingsAsync(ModalFile, "import { Button } from \"@acme/ui\";\nexport const DeleteInvoiceConfirm = () => <div role=\"dialog\" aria-modal=\"true\"><Button data-ui-id=\"confirm\" /></div>;\n");
        Assert.DoesNotContain(f, x => x.Item2.Rule == "popup-role");
    }

    [Fact]
    public async Task An_anchored_popup_file_needs_menu_listbox_or_dialog()
    {
        var bad = await FindingsAsync(MenuFile, "import { Button } from \"@acme/ui\";\nexport const StatusMenu = () => <div><Button data-ui-id=\"pick\" /></div>;\n");
        Assert.Single(bad, x => x.Item2.Rule == "popup-role");
        var ok = await FindingsAsync(MenuFile, "import { Button } from \"@acme/ui\";\nexport const StatusMenu = () => <ul role=\"menu\"><Button data-ui-id=\"pick\" /></ul>;\n");
        Assert.DoesNotContain(ok, x => x.Item2.Rule == "popup-role");
    }

    private static string Src(string body) => "import { Button, Dialog } from \"@acme/ui\";\nexport const DeleteInvoiceConfirm = () => " + body + ";\n";

    [Fact]
    public void A_component_root_a_spread_a_role_prop_or_an_unresolved_root_is_silent()
    {
        var m = Modal();
        Assert.Null(UiPopupFiles.MissingRole(m, ModalFile, Src("<Dialog><Button data-ui-id=\"confirm\" /></Dialog>")));
        Assert.Null(UiPopupFiles.MissingRole(m, ModalFile, Src("<ui.Menu><p /></ui.Menu>")));
        Assert.Null(UiPopupFiles.MissingRole(m, ModalFile, Src("(\n  <>\n    <p />\n  </>\n)")));
        Assert.Null(UiPopupFiles.MissingRole(m, ModalFile, "export const DeleteInvoiceConfirm = (props) => <div {...props}><p /></div>;"));
        Assert.Null(UiPopupFiles.MissingRole(m, ModalFile, "const extra = { role: \"dialog\" };\nexport const DeleteInvoiceConfirm = () => <div {...extra}><p /></div>;"));
        Assert.Null(UiPopupFiles.MissingRole(m, ModalFile, "export const DeleteInvoiceConfirm = ({ open }) => open ? <div><p /></div> : null;"));
        Assert.Null(UiPopupFiles.MissingRole(m, ModalFile, "export const DeleteInvoiceConfirm = () => <div role={r} />;"));
        Assert.Null(UiPopupFiles.MissingRole(m, ModalFile, Src("<div><ul role=\"menu\"><li /></ul></div>")));
    }

    [Fact]
    public void A_helper_file_and_a_spec_without_mode_are_not_judged()
    {
        Assert.Null(UiPopupFiles.MissingRole(Modal(), "src/components/ConfirmButtons.tsx", "export const ConfirmButtons = () => <div><p data-ui-id=\"confirm\" /></div>;"));
        var noMode = Screen("invoice-delete", "DeleteInvoiceConfirm", "", """{"screen":"invoice-delete","slots":{}}""", []);
        Assert.Null(UiPopupFiles.MissingRole(noMode, ModalFile, Src("<div><p /></div>")));
    }

    [Fact]
    public void A_plain_root_with_mapped_items_inside_and_a_native_dialog_still_fail()
    {
        const string Mapped = "export const DeleteInvoiceConfirm = ({ lines }) => {\n  const items = lines.map(l => <Item key={l} />);\n  return (\n    <div>{items}{lines.map(l => <li key={l} />)}</div>\n  );\n};\n";
        Assert.NotNull(UiPopupFiles.MissingRole(Modal(), ModalFile, Mapped));
        Assert.NotNull(UiPopupFiles.MissingRole(Modal(), ModalFile, Src("<dialog open><p /></dialog>")));
        // a mapped callback before the return is not mistaken for a component root
        Assert.Null(UiPopupFiles.MissingRole(Modal(), ModalFile, "export const DeleteInvoiceConfirm = ({ lines }) => {\n  const items = lines.map(l => <div key={l} />);\n  return <Dialog>{items}</Dialog>;\n};\n"));
    }

    public void Dispose()
    {
        try { Directory.Delete(_state, true); Directory.Delete(_tree, true); } catch (IOException) { }
    }
}
