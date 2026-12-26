using System.Text.Json.Nodes;
using Factory.Core;
using Factory.Harness.Registry;
using Factory.Integration.Tests.Support;
using Xunit;

namespace Factory.Integration.Tests.Registry;

/// The reader's half of designc's `designc.handover.ui/1` (F2): ui.json becomes Handover.Ui, and what it cannot trust it refuses.
public class UiHandoverReaderTests
{
    private static Task<Handover> Load(string dir) => new DesigncHandoverReader().LoadAsync(dir, S2Config.Default, CancellationToken.None);

    [Fact]
    public async Task ui_json_becomes_the_screens_with_texts_previews_and_holdout_hashes()
    {
        var h = UiHandoverDir.Create(holdoutSha: new string('a', 64));
        var ui = (await Load(h.Dir)).Ui.Single();
        Assert.Equal(("bordereaux", "BordereauxList", "src/BordereauxList.tsx"), (ui.Screen, ui.Component, ui.File));
        Assert.Equal("ui/specs/bordereaux.json", ui.Spec.Path);
        Assert.Contains("\"component\": \"BordereauxList\"", ui.Spec.Text);
        Assert.Equal(6, ui.Components.Length);
        Assert.Equal(40, ui.Previews.Length);
        Assert.Equal(new string('a', 64), ui.Holdout.Value);
    }

    [Fact]
    public async Task A_handover_without_ui_has_no_screens()
    {
        var dir = Path.Combine(Path.GetTempPath(), "s2-handover-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        const string elements = "{\"schema\":\"designc.handover.elements/1\",\"elements\":[]}";
        await File.WriteAllTextAsync(Path.Combine(dir, "elements.json"), elements);
        await File.WriteAllTextAsync(Path.Combine(dir, "handover.yaml"),
            $"id: 20261115-none\nelements: \"elements.json\"\nfiles:\n  - {{ path: \"elements.json\", hash: \"{DesigncHandoverReader.Hash16(elements)}\" }}\n");
        Assert.Empty((await Load(dir)).Ui);
    }

    /// designc's own example (docs/handover-ui.example.json, copied by selfcheck --update) is the contract: the reader must take its shape.
    [Fact]
    public async Task The_contract_example_is_readable()
    {
        var all = (await LoadExample(null)).Ui;
        Assert.Equal(2, all.Length);
        var ui = all[0];
        Assert.Equal(3, ui.Previews.Length);
        Assert.Equal("AC-UI-1", ui.HoldoutCases.Single().Criterion);
        Assert.Equal("ready", ui.HoldoutCases.Single().State);
        Assert.Equal(6, ui.Components.Length);
        Assert.Empty(ui.Planned); // an ui.json with no status keeps its old meaning
        Assert.True(ui.Layout is null);
        // The example's popup names its planned file; `File` stays what the spec says (here none).
        var popup = all[1];
        Assert.Equal(("renew-dialog", ""), (popup.Screen, popup.File));
        Assert.Equal(("src/loans/RenewDialog.tsx", false), (popup.Layout!.Value.File, popup.Layout.Value.Shared));
    }

    [Fact]
    public async Task A_component_marked_planned_is_read_as_planned()
    {
        var ui = (await LoadExample("Button")).Ui[0];
        Assert.Equal(["Button"], ui.Planned.ToArray());
        Assert.Equal(6, ui.Components.Length);
    }

    private static async Task<Handover> LoadExample(string? plannedName, Action<JsonNode>? shape = null)
    {
        var example = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "Fixtures", "designc", "handover-ui.json")))!;
        var dir = Directory.CreateTempSubdirectory("ui-contract").FullName;
        var files = new Dictionary<string, string>();
        void Stub(JsonNode f, string text)
        {
            var path = f["path"]!.GetValue<string>();
            Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(dir, path))!);
            File.WriteAllText(Path.Combine(dir, path), text);
            files[path] = text;
            f["sha256"] = DesigncHandoverReader.Sha256(text);
        }
        foreach (var s in example["screens"]!.AsArray())
        {
            // The example's popup is listed by no page: the test names it as the page's overlay (a popup needs no file in its spec), as designc's plan does.
            Stub(s!["spec"]!, s["screen"]!.GetValue<string>() == "renew-dialog" ? "{\"component\":\"RenewDialog\"}" : "{\"component\":\"BordereauxList\",\"file\":\"src/BordereauxList.tsx\"}");
            Stub(s["template"]!, "{}");
            foreach (var c in s["components"]!.AsArray()) Stub(c!, "{}");
        }
        example["screens"]![0]!["overlays"] = new JsonArray("renew-dialog");
        if (plannedName is not null)
            foreach (var c in example["screens"]![0]!["components"]!.AsArray().Where(c => c!["name"]!.GetValue<string>() == plannedName)) c!["status"] = "planned";
        shape?.Invoke(example);
        var uiText = example.ToJsonString();
        File.WriteAllText(Path.Combine(dir, "ui.json"), uiText); files["ui.json"] = uiText;
        const string elements = "{\"schema\":\"designc.handover.elements/1\",\"elements\":[]}";
        File.WriteAllText(Path.Combine(dir, "elements.json"), elements); files["elements.json"] = elements;
        var yaml = "id: 20261115-contract\nelements: \"elements.json\"\nui: \"ui.json\"\nui_screens: [\"bordereaux\", \"renew-dialog\"]\nfiles:\n"
            + string.Concat(files.Select(f => $"  - {{ path: \"{f.Key}\", hash: \"{DesigncHandoverReader.Hash16(f.Value)}\" }}\n"));
        File.WriteAllText(Path.Combine(dir, "handover.yaml"), yaml);

        return await Load(dir);
    }

    [Fact]
    public async Task A_popup_layout_is_read_with_its_shared_flag_and_a_missing_one_reads_as_before()
    {
        var shared = (await LoadExample(null, e => e["screens"]![1]!["layout"] = new JsonObject { ["file"] = "src/shared/HoldDialogs.tsx", ["shared"] = true })).Ui[1];
        Assert.Equal(("src/shared/HoldDialogs.tsx", true), (shared.Layout!.Value.File, shared.Layout.Value.Shared));
        var none = (await LoadExample(null, e => ((JsonObject)e["screens"]![1]!).Remove("layout"))).Ui[1];
        Assert.True(none.Layout is null);
        Assert.Equal("", none.File);
    }

    [Theory]
    [InlineData("/etc/RenewDialog.tsx")]
    [InlineData("../loans/RenewDialog.tsx")]
    [InlineData("src/../../RenewDialog.tsx")]
    [InlineData("src\\loans\\RenewDialog.tsx")]
    [InlineData("")]
    public async Task A_popup_layout_with_an_unsafe_or_empty_file_is_refused(string file)
    {
        var e = await Assert.ThrowsAsync<FactoryRejectedException>(() => LoadExample(null, x => x["screens"]![1]!["layout"] = new JsonObject { ["file"] = file }));
        Assert.Contains(e.Errors, x => x.Contains("layout file") && x.Contains("renew-dialog"));
    }

    [Fact]
    public async Task A_text_copy_whose_sha256_differs_from_ui_json_is_refused()
    {
        var h = UiHandoverDir.Create();
        h.ReplaceText("ui/pack/components/Button.json", "{\"name\":\"Button\"}"); // hash16 updated, ui.json's sha256 not
        var e = await Assert.ThrowsAsync<FactoryRejectedException>(() => Load(h.Dir));
        Assert.Contains(e.Errors, x => x.Contains("ui/pack/components/Button.json") && x.Contains("sha256"));
    }

    [Fact]
    public async Task A_spec_without_a_file_is_refused_because_the_page_test_is_always_generated()
    {
        var h = UiHandoverDir.Create(spec: t => t.Replace("  \"file\": \"src/BordereauxList.tsx\",\n", ""));
        var e = await Assert.ThrowsAsync<FactoryRejectedException>(() => Load(h.Dir));
        Assert.Contains(e.Errors, x => x.Contains("has no file, so the page test cannot be generated"));
    }

    [Fact]
    public async Task A_screen_missing_from_ui_screens_is_refused()
    {
        var h = UiHandoverDir.Create();
        var manifest = Path.Combine(h.Dir, "handover.yaml");
        await File.WriteAllTextAsync(manifest, (await File.ReadAllTextAsync(manifest)).Replace("ui_screens: [\"bordereaux\"]", "ui_screens: []"));
        var e = await Assert.ThrowsAsync<FactoryRejectedException>(() => Load(h.Dir));
        Assert.Contains(e.Errors, x => x.Contains("not in handover.yaml ui_screens"));
    }
}
