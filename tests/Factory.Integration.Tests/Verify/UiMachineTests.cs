using System.Text.Json;
using System.Text.Json.Nodes;
using Factory.Harness;
using Factory.Harness.Registry;
using Factory.Harness.Sandbox;
using Factory.Integration.Tests.Support;
using Factory.S2;
using Factory.S2.Git;
using Factory.S2.Teams;
using Xunit;
using Factory.Core;

namespace Factory.Integration.Tests.Verify;

using Core = Factory.Core.Core;

/// The screen's XState machine and test paths (designc docs/ui-state-graph.md): read from ui.json, given to the implementer in the brief,
/// turned into one generated test per path, and a failed path named in the ui: check. The `machine` and `paths` come from the pinned
/// designc fixture (handover-ui.json), so a change in designc's shape fails here when the pin moves.
public sealed class UiMachineTests : IDisposable
{
    private readonly string _state = Directory.CreateTempSubdirectory("ui-machine-state").FullName;
    public void Dispose() { try { Directory.Delete(_state, recursive: true); } catch (IOException) { } }

    private static (JsonNode Machine, JsonNode Paths) Pinned()
    {
        var fixture = JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "designc", "handover-ui.json")))!;
        var screen = fixture["screens"]![0]!;
        return (screen["machine"]!, screen["paths"]!);
    }

    private async Task<Handover> LoadAsync(bool withMachine)
    {
        var (machine, paths) = Pinned();
        var h = withMachine ? UiHandoverDir.Create(machine: machine, paths: paths) : UiHandoverDir.Create();
        return await new DesigncHandoverReader().LoadAsync(h.Dir, S2Config.Default, CancellationToken.None);
    }

    [Fact]
    public async Task The_reader_carries_the_machine_and_every_path_with_its_steps()
    {
        var (machine, paths) = Pinned();
        var ui = (await LoadAsync(true)).Ui.Single();
        Assert.Equal("loading", JsonNode.Parse(ui.Machine!.Value)!["initial"]!.GetValue<string>());
        Assert.Equal(paths.AsArray().Count, ui.Paths.Length);
        Assert.True(ui.Paths.Length >= 2);
        var withSteps = ui.Paths.First(p => p.Steps.Length > 0);
        var step = withSteps.Steps.First();
        Assert.Equal("loading", step.From);
        Assert.Equal("{\"event\":\"data arrives\"}", JsonNode.Parse(step.On)!.ToJsonString());
        Assert.Equal(withSteps.Steps.Last().To, withSteps.Target);
    }

    [Fact]
    public async Task A_ui_json_without_machine_or_paths_reads_as_it_always_did()
    {
        var ui = (await LoadAsync(false)).Ui.Single();
        Assert.True(FSharpOptionIsNone(ui.Machine));
        Assert.True(ui.Paths.IsEmpty);
    }

    private static JsonNode Overlay() => JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "ui-preview-app", "overlay-machine.json")))!;

    [Fact]
    public async Task A_page_with_overlays_reads_its_overlays_and_the_combined_machine_and_pair_paths()
    {
        var o = Overlay();
        var h = UiHandoverDir.Create(machine: o["machine"], paths: o["paths"], overlays: new JsonArray("bordereaux-menu", "bordereaux-bulk"));
        var ui = (await new DesigncHandoverReader().LoadAsync(h.Dir, S2Config.Default, CancellationToken.None)).Ui.Single();
        Assert.Equal(["bordereaux-menu", "bordereaux-bulk"], ui.Overlays);
        Assert.Equal("parallel", JsonNode.Parse(ui.Machine!.Value)!["type"]!.GetValue<string>());
        Assert.Equal("ready|bordereaux-bulk/editing", ui.Paths[1].Target);
        Assert.Equal("ready|bordereaux-menu/open", ui.Paths[1].Steps[0].To);
        Assert.True(UiOverlayPathTest.isCombined(ui.Machine.Value));
        // and through the run-dir json
        var back = Core.ParseHandover(Core.HandoverJson(await new DesigncHandoverReader().LoadAsync(h.Dir, S2Config.Default, CancellationToken.None))).Ui.Single();
        Assert.Equal(ui.Overlays, back.Overlays);
    }

    [Fact]
    public async Task A_ui_json_without_overlays_has_none_and_an_overlay_screen_needs_no_page_file()
    {
        Assert.True((await LoadAsync(false)).Ui.Single().Overlays.IsEmpty);
        // A screen named in a page's `overlays` is built inside that page: its spec need not say which file it lives in.
        var h = UiHandoverDir.Create(overlays: new JsonArray("bordereaux"), spec: t => t.Replace("\"file\": \"src/BordereauxList.tsx\",", ""));
        var ui = (await new DesigncHandoverReader().LoadAsync(h.Dir, S2Config.Default, CancellationToken.None)).Ui.Single();
        Assert.Equal("", ui.File);
        Assert.Empty(UiOverlay.pages(Core.ToList([ui])));
    }

    private static bool FSharpOptionIsNone(Microsoft.FSharp.Core.FSharpOption<string> o) => Microsoft.FSharp.Core.FSharpOption<string>.get_IsNone(o);

    [Fact]
    public async Task The_machine_and_paths_survive_the_run_dir_json()
    {
        var handover = await LoadAsync(true);
        var back = Core.ParseHandover(Core.HandoverJson(handover));
        Assert.Equal(JsonNode.Parse(handover.Ui.Single().Machine!.Value)!.ToJsonString(), JsonNode.Parse(back.Ui.Single().Machine!.Value)!.ToJsonString());
        Assert.Equal(handover.Ui.Single().Paths.Length, back.Ui.Single().Paths.Length);
    }

    [Fact]
    public async Task The_brief_gives_the_machine_verbatim_and_tells_the_implementer_to_use_it()
    {
        var handover = await LoadAsync(true);
        var machine = handover.Ui.Single().Machine!.Value;
        var section = UiBrief.section(Core.ToList(handover.Ui))!.Value;
        Assert.Contains("useMachine(createMachine(machine))", section);
        Assert.Contains(machine, section);
        var plain = UiBrief.section(Core.ToList((await LoadAsync(false)).Ui))!.Value;
        Assert.DoesNotContain("useMachine", plain);
    }

    private async Task<(GitWorkspace Git, string Integration, Handover Handover)> SeedAsync(bool withMachine)
    {
        var fx = await UiPreviewFixture.CreateAsync();
        var (machine, paths) = Pinned();
        var h = withMachine ? UiHandoverDir.Create(machine: machine, paths: paths) : UiHandoverDir.Create();
        var state = Directory.CreateTempSubdirectory("seed").FullName; // one per seed: a test may seed twice
        var json = await HandoverInput.ResolveAsync(h.Dir, state, default);
        var handover = Core.ParseHandover(await File.ReadAllTextAsync(json));
        var runDir = Path.Combine(state, "runs", "r1");
        HandoverInput.CopyUiPreviewsToRun(handover, json, runDir);
        var git = new GitWorkspace(fx.Repo, Path.Combine(state, "ws"));
        var integration = await git.EnsureIntegrationAsync("r1", "main", default);
        await UiContractSeed.SeedAsync(git, "r1", integration, handover, runDir, default);
        return (git, integration, handover);
    }

    [Fact]
    public async Task Seeding_writes_one_test_per_path_and_nothing_for_a_screen_without_a_machine()
    {
        var s = await SeedAsync(true);
        var text = File.ReadAllText(Path.Combine(s.Integration, "ui-contract", "tests", "bordereaux.paths.page.test.tsx"));
        var paths = s.Handover.Ui.Single().Paths;
        Assert.Equal(paths.Length, text.Split('\n').Count(l => l.StartsWith("  test(\"path ")));
        Assert.Contains("describe(\"bordereaux paths\"", text);
        Assert.Contains("test(\"path 2: loading > ready\"", text);
        Assert.Contains("{\"click\":{\"role\":\"button\",\"name\":\"Clear all\"}}", text);
        Assert.Contains("{\"fill\":{\"role\":\"combobox\",\"name\":\"Cedant\"}}", text);

        var none = await SeedAsync(false);
        Assert.False(File.Exists(Path.Combine(none.Integration, "ui-contract", "tests", "bordereaux.paths.page.test.tsx")));
    }

    private async Task<(List<VerifyOutcome> Outcomes, MemoryLedger Ledger)> CheckAsync(params (string Title, string Status)[] results)
    {
        var s = await SeedAsync(true);
        var states = UiSpecStates.ofSpec(s.Handover.Ui.Single().Spec.Text).ToArray();
        var fake = new FakeUiSandboxes(new LocalSandboxFactory(), states);
        fake.PathResults.AddRange(results);
        var ledger = new MemoryLedger();
        var outcomes = await new UiPageCheck(ledger, fake, UiPageCheck.DefaultCommand)
            .RunAsync("r1", s.Handover, Core.ToList<PlannedTask>([]), s.Git, s.Integration, TimeSpan.FromMinutes(1), default);
        return (outcomes, ledger);
    }

    [Fact]
    public async Task A_failed_path_fails_the_ui_check_and_the_result_names_the_path()
    {
        var count = Pinned().Paths.AsArray().Count;
        var results = Enumerable.Range(1, count).Select(i => (Title: $"path {i}: loading > ready", Status: i == 2 ? "failed" : "passed")).ToArray();
        var (outcomes, ledger) = await CheckAsync(results);
        var o = Assert.Single(outcomes);
        Assert.Equal(1, o.ExitCode);
        Assert.Contains("bordereaux: path - path 2: loading > ready: AssertionError: the aria snapshot differs", o.OutputTail);
        Assert.DoesNotContain("path 1:", o.OutputTail);
    }

    [Fact]
    public async Task All_paths_passing_passes_and_a_path_that_did_not_run_is_could_not_run()
    {
        var count = Pinned().Paths.AsArray().Count;
        var all = Enumerable.Range(1, count).Select(i => (Title: $"path {i}: x", Status: "passed")).ToArray();
        Assert.Equal(0, Assert.Single((await CheckAsync(all)).Outcomes).ExitCode);
        Assert.Equal(3, Assert.Single((await CheckAsync(all.Take(count - 1).ToArray())).Outcomes).ExitCode);
    }
}
