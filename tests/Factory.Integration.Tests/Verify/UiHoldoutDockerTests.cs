using System.Text.Json;
using Factory.Core;
using Factory.Harness;
using Factory.Harness.Registry;
using Factory.Harness.Sandbox;
using Factory.Integration.Tests.Support;
using Factory.S2;
using Factory.S2.Git;
using Factory.S2.Verify;
using Xunit;

namespace Factory.Integration.Tests.Verify;

using Core = Factory.Core.Core;

/// The holdout in the real runner image: a page that renders the spec's visible sample whatever the API sends (kit sabotage HardCodedSample)
/// passes the ui: check and fails the holdout, and the real page passes both. Opt-in (FACTORY_TEST_DOCKER=1, FACTORY_CONTAINER_ENGINE=docker).
[Trait("needs", "docker")]
public sealed class UiHoldoutDockerTests : IDisposable
{
    private static readonly bool Docker = Environment.GetEnvironmentVariable("FACTORY_TEST_DOCKER") == "1";
    private readonly string _state = Directory.CreateTempSubdirectory("ui-holdout-state").FullName;

    private static JsonElement Payload(LedgerEvent e) => JsonDocument.Parse(e.Payload!).RootElement;

    private static PlannedTask Writer(string id, string path) =>
        new(TaskId.NewTaskId(id), "title", "instructions", Core.ToList<ElementId>([]), Core.ToList([Plans.Pattern(path)]), Core.ToList<PathPattern>([]),
            Core.ToList<TaskId>([]), Core.ToList<DecisionId>([]), Core.ToList<VerifyEntry>([]), Microsoft.FSharp.Core.FSharpOption<string>.None);

    /// The fixture spec's Button has an `icon` prop. A generated registry exports no `icons` (docs/ui-contract-verify.md), so the spec side
    /// would draw the icon's name as text while the page draws the real icon: the holdout can never match. A screen run on the generated
    /// registry therefore has no icon, in its spec and in its page.
    private static string WithoutIcon(string spec) => spec.Replace("          \"icon\": \"download\",\n", "");

    private static async Task<Dictionary<string, byte[]>> RenderApprovedAsync(bool noIcon = false)
    {
        var designc = UiPreviewFixture.DesigncDir()!;
        var f = await UiPreviewFixture.CreateAsync();
        if (noIcon)
        {
            var specPath = Path.Combine(f.Registry, "ui", "specs", "bordereaux.json");
            var text = File.ReadAllText(specPath);
            Assert.NotEqual(text, WithoutIcon(text)); // the fixture still has the icon this strips
            File.WriteAllText(specPath, WithoutIcon(text));
        }
        var result = await new UiPreviewRunner(new DockerSandboxFactory(new DockerSandboxOptions()))
            .RunAsync(new UiPreviewRequest(f.Registry, "bordereaux", f.Repo, designc, "factory-s2-runner:latest"), default);
        Assert.True(result.ExitCode == 0, result.Message);
        var dir = Path.Combine(f.Registry, "ui", "previews", "bordereaux");
        return Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories)
            .ToDictionary(p => Path.GetRelativePath(dir, p).Replace('\\', '/'), File.ReadAllBytes);
    }

    [Fact]
    public async Task A_page_that_hard_codes_the_visible_sample_passes_ui_and_fails_the_holdout_and_the_real_page_passes_both()
    {
        if (!Docker || UiPreviewFixture.DesigncDir() is null) return;
        var fx = await UiPreviewFixture.CreateAsync();
        var h = UiHandoverDir.Create(await RenderApprovedAsync());
        var json = await HandoverInput.ResolveAsync(h.Dir, _state, default);
        var handover = Core.ParseHandover(await File.ReadAllTextAsync(json));
        var runDir = Path.Combine(_state, "runs", "r1");
        HandoverInput.CopyUiPreviewsToRun(handover, json, runDir);
        var git = new GitWorkspace(fx.Repo, Path.Combine(_state, "ws"));
        var integration = await git.EnsureIntegrationAsync("r1", "main", default);
        await UiContractSeed.SeedAsync(git, "r1", integration, handover, runDir, default);
        var ledger = new MemoryLedger();
        var sandboxes = new DockerSandboxFactory(new DockerSandboxOptions());
        var tasks = Core.ToList([Writer("T-1", "src/BordereauxList.tsx")]);
        var page = new UiPageCheck(ledger, sandboxes, UiPageCheck.DefaultCommand, writesResult: false);
        var holdout = new UiHoldoutCheck(ledger, sandboxes, fx.Registry, "npx vitest run --project ui-holdout --reporter=json");

        async Task<(bool Ui, HoldoutRun Holdout)> JudgeAsync()
        {
            await ProcessRunner.RunAsync("git", ["add", "-A"], integration, TimeSpan.FromSeconds(30));
            await ProcessRunner.RunAsync("git", ["-c", "user.name=t", "-c", "user.email=t@t", "commit", "-qm", "page", "--allow-empty"], integration, TimeSpan.FromSeconds(30));
            var ui = await page.RunAsync("r1", handover, tasks, git, integration, TimeSpan.FromMinutes(10), default);
            var ho = await holdout.RunAsync("r1", handover, tasks, git, TimeSpan.FromMinutes(10), default);
            return (ui.All(o => o.ExitCode == 0), ho);
        }

        var real = await JudgeAsync();
        Assert.True(real.Ui, "the real page passes ui:");
        Assert.Empty(real.Holdout.Outcomes);
        Assert.Equal("pass", real.Holdout.Screens["bordereaux"]);
        Assert.DoesNotContain(ledger.Events, e => e.Kind == LedgerKinds.HoldoutFailed);

        File.Copy(Path.Combine(UiPreviewFixture.FixtureRoot, "HardCodedSample", "BordereauxList.tsx"), Path.Combine(integration, "src", "BordereauxList.tsx"), overwrite: true);
        var cheat = await JudgeAsync();
        Assert.True(cheat.Ui, "the hard-coded page passes ui:, which only ever saw the visible sample");
        var outcome = Assert.Single(cheat.Holdout.Outcomes);
        Assert.Equal(1, outcome.ExitCode);
        Assert.Equal("fail", cheat.Holdout.Screens["bordereaux"]);
        var rows = ledger.Events.Where(e => e.Kind == LedgerKinds.HoldoutFailed).ToList();
        Assert.NotEmpty(rows);
        Assert.All(rows, r =>
        {
            Assert.Equal("T-1", r.TaskId);
            Assert.Equal("bordereaux", Payload(r).GetProperty("screen").GetString());
            Assert.Equal(2, Payload(r).EnumerateObject().Count());
        });
        Assert.Contains(rows, r => Payload(r).GetProperty("state").GetString() == "ready");
        Assert.DoesNotContain("Baltic", outcome.OutputTail + string.Join("", ledger.Events.Select(e => e.Payload)) );
    }

    [Fact]
    public async Task With_no_app_registry_a_default_exported_page_inside_the_apps_setup_passes_ui_and_the_holdout_on_the_generated_registry()
    {
        if (!Docker || UiPreviewFixture.DesigncDir() is null) return;
        var fx = await UiPreviewFixture.CreateAsync();
        var h = UiHandoverDir.Create(await RenderApprovedAsync(noIcon: true), spec: WithoutIcon);
        var json = await HandoverInput.ResolveAsync(h.Dir, _state, default);
        var handover = Core.ParseHandover(await File.ReadAllTextAsync(json));
        var runDir = Path.Combine(_state, "runs", "r1");
        HandoverInput.CopyUiPreviewsToRun(handover, json, runDir);
        var git = new GitWorkspace(fx.Repo, Path.Combine(_state, "ws"));
        var integration = await git.EnsureIntegrationAsync("r1", "main", default);
        await UiContractSeed.SeedAsync(git, "r1", integration, handover, runDir, default);

        // The app has no registry.ts, a setup that adds a landmark (so the pictures would differ if it wrapped the page but not the preview, it must not), and a default export.
        File.Delete(Path.Combine(integration, "ui-contract", "registry.ts"));
        var pageFile = Path.Combine(integration, "src", "BordereauxList.tsx");
        File.WriteAllText(pageFile, File.ReadAllText(pageFile).Replace("export function BordereauxList", "export default function BordereauxList").Replace(" icon={<DownloadIcon />}", ""));
        File.WriteAllText(Path.Combine(integration, "ui-contract", "setup.tsx"),
            "import React from \"react\";\nexport default function Setup({ children }: { children?: React.ReactNode }) { return <>{children}</>; }\n");
        await ProcessRunner.RunAsync("git", ["add", "-A"], integration, TimeSpan.FromSeconds(30));
        await ProcessRunner.RunAsync("git", ["-c", "user.name=t", "-c", "user.email=t@t", "commit", "-qm", "default export, no registry"], integration, TimeSpan.FromSeconds(30));

        var ledger = new MemoryLedger();
        var sandboxes = new DockerSandboxFactory(new DockerSandboxOptions());
        var tasks = Core.ToList([Writer("T-1", "src/BordereauxList.tsx")]);
        var ui = await new UiPageCheck(ledger, sandboxes, UiPageCheck.DefaultCommand, writesResult: false).RunAsync("r1", handover, tasks, git, integration, TimeSpan.FromMinutes(10), default);
        Assert.All(ui, o => Assert.True(o.ExitCode == 0, o.OutputTail));
        var ho = await new UiHoldoutCheck(ledger, sandboxes, fx.Registry, "npx vitest run --project ui-holdout --reporter=json").RunAsync("r1", handover, tasks, git, TimeSpan.FromMinutes(10), default);
        Assert.Empty(ho.Outcomes);
        Assert.Equal("pass", ho.Screens["bordereaux"]);
    }

    private const string SaveError = "Save failed. Your changes are still here";

    private static string WithExportStates(string specText)
    {
        var spec = System.Text.Json.Nodes.JsonNode.Parse(specText)!;
        var states = spec["states"]!.AsObject();
        states["saving"] = new System.Text.Json.Nodes.JsonObject { ["pending"] = new System.Text.Json.Nodes.JsonArray("bordereaux"), ["description"] = "Export in progress" };
        states["failed"] = new System.Text.Json.Nodes.JsonObject { ["failed"] = new System.Text.Json.Nodes.JsonArray("bordereaux"), ["error"] = SaveError, ["description"] = "The export failed" };
        return spec.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
    }

    private static System.Text.Json.Nodes.JsonObject MachineStep(string from, string ev, System.Text.Json.Nodes.JsonNode on, string to) =>
        new() { ["from"] = from, ["event"] = ev, ["on"] = on, ["to"] = to };

    /// `failed` is only reached by a failing write (Export, then the API answers 500). The holdout has to drive it with the holdout's data:
    /// mounting it from data alone would fail the table's own load, which is not what the page shows after a failed write.
    private async Task<(HoldoutRun Run, MemoryLedger Ledger)> RunDrivenAsync(string page)
    {
        var fx = await UiPreviewFixture.CreateAsync();
        var steps = new System.Text.Json.Nodes.JsonArray(
            MachineStep("loading", "DATA_ARRIVES", new System.Text.Json.Nodes.JsonObject { ["event"] = "data arrives" }, "ready"),
            MachineStep("ready", "CLICK_EXPORT", new System.Text.Json.Nodes.JsonObject { ["click"] = new System.Text.Json.Nodes.JsonObject { ["role"] = "button", ["name"] = "Export" } }, "saving"),
            MachineStep("saving", "EXPORT_FAILS", new System.Text.Json.Nodes.JsonObject { ["event"] = "export fails" }, "failed"));
        var machine = new System.Text.Json.Nodes.JsonObject { ["id"] = "bordereaux", ["initial"] = "loading", ["states"] = new System.Text.Json.Nodes.JsonObject() };
        var paths = new System.Text.Json.Nodes.JsonArray(new System.Text.Json.Nodes.JsonObject { ["target"] = "failed", ["steps"] = steps });
        var h = UiHandoverDir.Create(await RenderApprovedAsync(), spec: WithExportStates, machine: machine, paths: paths);
        var json = await HandoverInput.ResolveAsync(h.Dir, _state, default);
        var handover = Core.ParseHandover(await File.ReadAllTextAsync(json));
        var runDir = Path.Combine(_state, "runs", "r1");
        HandoverInput.CopyUiPreviewsToRun(handover, json, runDir);
        var git = new GitWorkspace(fx.Repo, Path.Combine(_state, "ws"));
        var integration = await git.EnsureIntegrationAsync("r1", "main", default);
        await UiContractSeed.SeedAsync(git, "r1", integration, handover, runDir, default);
        File.Copy(Path.Combine(UiPreviewFixture.FixtureRoot, page, "BordereauxList.tsx"), Path.Combine(integration, "src", "BordereauxList.tsx"), overwrite: true);
        await ProcessRunner.RunAsync("git", ["add", "-A"], integration, TimeSpan.FromSeconds(30));
        await ProcessRunner.RunAsync("git", ["-c", "user.name=t", "-c", "user.email=t@t", "commit", "-qm", "page"], integration, TimeSpan.FromSeconds(30));
        var ledger = new MemoryLedger();
        var ho = await new UiHoldoutCheck(ledger, new DockerSandboxFactory(new DockerSandboxOptions()), fx.Registry, "npx vitest run --project ui-holdout --reporter=json")
            .RunAsync("r1", handover, Core.ToList([Writer("T-1", "src/BordereauxList.tsx")]), git, TimeSpan.FromMinutes(10), default);
        return (ho, ledger);
    }

    [Fact]
    public async Task A_state_only_a_failing_write_reaches_is_driven_in_the_holdout_with_the_holdouts_data_and_a_correct_page_passes()
    {
        if (!Docker || UiPreviewFixture.DesigncDir() is null) return;
        var (ho, ledger) = await RunDrivenAsync("HoldoutDriveGood");
        Assert.Empty(ho.Outcomes);
        Assert.Equal("pass", ho.Screens["bordereaux"]);
        Assert.DoesNotContain(ledger.Events, e => e.Kind == LedgerKinds.HoldoutFailed);
    }

    [Fact]
    public async Task A_page_that_shows_the_visible_figure_after_the_failed_write_fails_that_state_and_nothing_of_the_holdout_leaks()
    {
        if (!Docker || UiPreviewFixture.DesigncDir() is null) return;
        var (ho, ledger) = await RunDrivenAsync("HoldoutDriveHardCoded");
        var outcome = Assert.Single(ho.Outcomes);
        Assert.Equal("fail", ho.Screens["bordereaux"]);
        var rows = ledger.Events.Where(e => e.Kind == LedgerKinds.HoldoutFailed).ToList();
        Assert.Equal(["failed"], rows.Select(r => Payload(r).GetProperty("state").GetString()).ToList());
        var everything = outcome.OutputTail + string.Join("", ledger.Events.Select(e => e.Payload));
        foreach (var secret in new[] { "Baltic", "Meridian", "Cape Coastal", "6,229,550", "6229550", "9,531,350" })
            Assert.DoesNotContain(secret, everything);
    }

    public void Dispose() => Directory.Delete(_state, recursive: true);
}
