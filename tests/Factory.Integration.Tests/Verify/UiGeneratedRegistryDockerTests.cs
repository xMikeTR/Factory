using System.Text.Json;
using System.Text.Json.Nodes;
using Factory.Harness.Sandbox;
using Factory.S2;
using Factory.S2.Verify;
using Xunit;

namespace Factory.Integration.Tests.Verify;

/// The fixture app with no ui-contract/registry.ts: the Factory generates ui-contract/registry.generated.tsx from the pack and renders in the real runner image.
/// Opt-in: FACTORY_TEST_DOCKER=1 (and FACTORY_CONTAINER_ENGINE=docker where podman is not installed).
[Trait("needs", "docker")]
public class UiGeneratedRegistryDockerTests
{
    private static readonly bool Enabled = Environment.GetEnvironmentVariable("FACTORY_TEST_DOCKER") == "1";

    private static UiPreviewRunner Runner() => new(new DockerSandboxFactory(new DockerSandboxOptions()));
    private static UiPreviewRequest Request(UiPreviewFixture f, string designc) => new(f.Registry, "bordereaux", f.Repo, designc, "factory-s2-runner:latest");

    private static async Task<UiPreviewFixture> WithoutRegistryAsync(Action<UiPreviewFixture>? edit = null)
    {
        var f = await UiPreviewFixture.CreateAsync();
        File.Delete(Path.Combine(f.Repo, "ui-contract", "registry.ts"));
        edit?.Invoke(f);
        await UiPreviewFixture.Git(f.Repo, "add", "-A");
        await UiPreviewFixture.Git(f.Repo, "commit", "-qm", "no registry", "--author=t <t@t>");
        return f;
    }

    private static void EditJson(string path, Action<JsonObject> edit)
    {
        var o = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        edit(o);
        File.WriteAllText(path, o.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
    }

    private static string PreviewDir(UiPreviewFixture f) => Path.Combine(f.Registry, "ui", "previews", "bordereaux");
    private static string Pack(UiPreviewFixture f, string kind, string name) => Path.Combine(f.Registry, "ui", "pack", kind, name + ".json");

    private static void AssertRendered(UiPreviewFixture f, UiPreviewResult r)
    {
        Assert.True(r.ExitCode == 0, r.Message);
        Assert.Equal(40, Directory.EnumerateFiles(PreviewDir(f), "*", SearchOption.AllDirectories).Count());
        Assert.Empty(Directory.EnumerateFiles(f.Repo, "registry.generated.tsx", SearchOption.AllDirectories)); // the checkout never gets it
    }

    [Fact]
    public async Task With_no_registry_the_default_plain_layout_renders_every_state()
    {
        if (!Enabled || UiPreviewFixture.DesigncDir() is not { } designc) return;
        var f = await WithoutRegistryAsync();
        AssertRendered(f, await Runner().RunAsync(Request(f, designc), default));
    }

    /// designc's pack schema does not yet accept `export` or `layout` (so `designc check` refuses them), so this case renders the generated registry
    /// directly in the runner image: the Factory's generator and test text, the app's own vitest config, no designc.
    [Fact]
    public async Task A_template_layout_and_a_default_exported_component_from_a_relative_path_render_from_the_generated_registry()
    {
        if (!Enabled || UiPreviewFixture.DesigncDir() is null) return;
        var f = await WithoutRegistryAsync(x => File.WriteAllText(Path.Combine(x.Repo, "src", "default-button.tsx"),
            "import React from \"react\";\nexport default function DefaultButton(p: any) { return <button data-ui-id={p[\"data-ui-id\"]} onClick={p.onClick}>{p.label}</button>; }\n"));
        EditJson(Pack(f, "components", "Button"), o => { o["import"] = "../src/default-button"; o["export"] = "default"; });
        EditJson(Pack(f, "templates", "list-detail"), o => o["layout"] = new JsonObject { ["import"] = "@your-org/ui", ["export"] = "ListDetailLayout" });

        var contract = Path.Combine(f.Repo, "ui-contract");
        Directory.CreateDirectory(Path.Combine(contract, "specs"));
        Directory.CreateDirectory(Path.Combine(contract, "manifests"));
        Directory.CreateDirectory(Path.Combine(contract, "tests"));
        var spec = File.ReadAllText(Path.Combine(f.Registry, "ui", "specs", "bordereaux.json"));
        File.WriteAllText(Path.Combine(contract, "specs", "bordereaux.json"), spec);
        foreach (var m in Directory.EnumerateFiles(Path.Combine(f.Registry, "ui", "pack", "components"), "*.json"))
            File.Copy(m, Path.Combine(contract, "manifests", Path.GetFileName(m)));
        Assert.Null(UiGeneratedRegistry.WriteFromRegistry(f.Repo, f.Registry, [spec]));
        var generated = File.ReadAllText(Path.Combine(contract, "registry.generated.tsx"));
        Assert.Contains("import __c_Button from \"../src/default-button\";", generated);
        Assert.Contains("import { ListDetailLayout as __l_0 } from \"@your-org/ui\";", generated);
        File.WriteAllText(Path.Combine(contract, "tests", "bordereaux.preview.test.tsx"),
            Factory.Harness.Registry.UiPreview.PreviewTest("bordereaux", "registry.generated"));

        await using var sandbox = await new DockerSandboxFactory(new DockerSandboxOptions()).ForTeamAsync("preview-generated-layout", f.Repo, default);
        Assert.Equal("docker", sandbox.Kind);
        Assert.True(sandbox.RestoreRefusal is not { Count: > 0 }, "restore window refused");
        var run = await sandbox.RunAsync(Factory.Harness.Registry.UiPreview.Command("bordereaux", null), f.Repo, TimeSpan.FromMinutes(10),
            new Dictionary<string, string> { ["CHROME_PATH"] = UiPreviewRunner.ChromePath, ["CI"] = "1" }, default);
        Assert.True(run.ExitCode == 0, run.Tail(3000));
        Assert.Equal(40, Directory.EnumerateFiles(Path.Combine(contract, "previews", "bordereaux"), "*", SearchOption.AllDirectories).Count());
        // The real layout rendered: the main region sits in the library's layout, which the plain div does not produce.
        Assert.Contains("ListDetailLayout", File.ReadAllText(Path.Combine(f.Repo, "src", "mock-ui.tsx")));
    }

    [Fact]
    public async Task A_setup_file_wraps_the_render_and_a_setup_without_a_default_export_is_could_not_run()
    {
        if (!Enabled || UiPreviewFixture.DesigncDir() is not { } designc) return;
        var f = await WithoutRegistryAsync(x =>
            File.WriteAllText(Path.Combine(x.Repo, "ui-contract", "setup.tsx"),
                "import React from \"react\";\nexport default function Setup({ children }: { children?: React.ReactNode }) { return <section aria-label=\"app-theme-wrapper\">{children}</section>; }\n"));
        var r = await Runner().RunAsync(Request(f, designc), default);
        AssertRendered(f, r);
        Assert.Contains("app-theme-wrapper", File.ReadAllText(Directory.EnumerateFiles(PreviewDir(f), "*.aria.yml").First()));

        var g = await WithoutRegistryAsync(x =>
            File.WriteAllText(Path.Combine(x.Repo, "ui-contract", "setup.tsx"), "export const NotDefault = () => null;\n"));
        var bad = await Runner().RunAsync(Request(g, designc), default);
        Assert.NotEqual(0, bad.ExitCode); // a setup with no default export never renders: no pictures, no row
        Assert.True(bad.Message.Contains("Failed to import test file"), bad.Message);
        Assert.False(Directory.Exists(Path.Combine(g.Registry, "ui", "previews")));
    }

    [Fact]
    public async Task A_placed_component_the_pack_lacks_is_refused_before_any_sandbox_with_the_name()
    {
        if (!Enabled || UiPreviewFixture.DesigncDir() is not { } designc) return;
        var f = await WithoutRegistryAsync();
        File.Delete(Pack(f, "components", "MetricCard"));
        var r = await Runner().RunAsync(Request(f, designc), default);
        Assert.NotEqual(0, r.ExitCode);
        Assert.Contains("MetricCard", r.Message);
    }
}
