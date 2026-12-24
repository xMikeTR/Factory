using System.Text.Json;
using System.Text.Json.Nodes;
using Factory.Core;
using Factory.Harness.Registry;
using Factory.Integration.Tests.Support;
using Factory.S2;
using Factory.S2.Git;
using Factory.S2.Quality;
using Xunit;

namespace Factory.Integration.Tests.Verify;

using Core = Factory.Core.Core;

/// The generated state-machine file: decided once from the base, seeded with the other UI inputs, part of the baseline, and used by the page check.
public sealed class UiMachineFileSeedTests : IDisposable
{
    private readonly string _state = Directory.CreateTempSubdirectory("ui-machine-state").FullName;
    private readonly string _tree = Directory.CreateTempSubdirectory("ui-machine-tree").FullName;
    private const string MachinePath = "src/bordereaux.machine.g.ts";

    private static JsonNode Overlay() => JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "ui-preview-app", "overlay-machine.json")))!;

    private sealed record Seeded(GitWorkspace Git, string Repo, string Integration, string RunDir, Handover Handover, IReadOnlyList<UiContractSeed.MachineDecision> Decisions);

    private async Task<Seeded> SeedAsync(string name, Func<string, Task>? changeBase = null)
    {
        var fx = await UiPreviewFixture.CreateAsync();
        if (changeBase is not null)
        {
            await changeBase(fx.Repo);
            await UiPreviewFixture.Git(fx.Repo, "add", "-A");
            await UiPreviewFixture.Git(fx.Repo, "commit", "-qm", "base change");
        }
        var o = Overlay();
        var h = UiHandoverDir.Create(machine: o["machine"], paths: o["paths"], overlays: new JsonArray("bordereaux-menu", "bordereaux-bulk"));
        var json = await HandoverInput.ResolveAsync(h.Dir, _state, default);
        var handover = Core.ParseHandover(await File.ReadAllTextAsync(json));
        var runDir = Path.Combine(_state, "runs", name);
        HandoverInput.CopyUiPreviewsToRun(handover, json, runDir);
        var git = new GitWorkspace(fx.Repo, Path.Combine(_state, "ws-" + name));
        var integration = await git.EnsureIntegrationAsync(name, "main", default);
        var decisions = await UiContractSeed.SeedAsync(git, name, integration, handover, runDir, default);
        return new(git, fx.Repo, integration, runDir, handover, decisions);
    }

    [Fact]
    public async Task The_file_is_committed_with_the_seed_and_is_in_the_baseline()
    {
        var s = await SeedAsync("r1");
        var d = Assert.Single(s.Decisions);
        Assert.Equal((MachinePath, "generated"), (d.File, d.Reason));
        var text = File.ReadAllText(Path.Combine(s.Integration, MachinePath));
        Assert.Contains("export const machine = createMachine(", text);
        Assert.Equal(UiMachineFile.generate(UiContractSeed.WithMachineFiles(s.Handover, s.RunDir).Ui.Single())!.Value.Item2, text);
        Assert.Empty(await s.Git.ChangedPathsAsync(s.Integration, default)); // in the seed commit
        Assert.Contains(UiContractSeed.Hashes(s.Integration, [MachinePath]).Keys, k => k == MachinePath);
        Assert.Contains(MachinePath, await File.ReadAllTextAsync(Path.Combine(s.RunDir, "ui-baseline.json")));
        Assert.Empty(await UiContractSeed.DriftAsync(s.Integration, s.RunDir, default));
        Assert.Contains(MachinePath, await UiContractSeed.UnchangedSeededAsync(s.Integration, s.RunDir, default)); // the merge does not count it as agent lines
    }

    [Fact]
    public async Task An_edit_or_a_deletion_of_the_file_is_drift()
    {
        var s = await SeedAsync("r2");
        var path = Path.Combine(s.Integration, MachinePath);
        File.AppendAllText(path, "// an agent loosened it\n");
        Assert.Contains(await UiContractSeed.DriftAsync(s.Integration, s.RunDir, default), l => l.StartsWith("modified") && l.Contains("bordereaux.machine.g.ts"));
        Assert.DoesNotContain(MachinePath, await UiContractSeed.UnchangedSeededAsync(s.Integration, s.RunDir, default));
        File.Delete(path);
        Assert.Contains(await UiContractSeed.DriftAsync(s.Integration, s.RunDir, default), l => l.StartsWith("missing") && l.Contains("bordereaux.machine.g.ts"));
    }

    [Fact]
    public async Task A_baseline_from_before_machine_files_resumes_cleanly()
    {
        var s = await SeedAsync("r3");
        // an old run: no decision file, and a baseline without the file
        File.Delete(Path.Combine(s.RunDir, "ui-machine.json"));
        var baselinePath = Path.Combine(s.RunDir, "ui-baseline.json");
        var old = JsonSerializer.Deserialize<Dictionary<string, string>>(await File.ReadAllTextAsync(baselinePath))!;
        old.Remove(MachinePath);
        await File.WriteAllTextAsync(baselinePath, JsonSerializer.Serialize(old));
        Assert.Empty(await UiContractSeed.DriftAsync(s.Integration, s.RunDir, default));
        Assert.DoesNotContain(MachinePath, await UiContractSeed.UnchangedSeededAsync(s.Integration, s.RunDir, default));
        Assert.Null(UiContractSeed.WithMachineFiles(s.Handover, s.RunDir).Ui.Single().MachineFile?.Value);
        // seeding again is a no-op, and decides nothing
        Assert.Empty(await UiContractSeed.SeedAsync(s.Git, "r3", s.Integration, s.Handover, s.RunDir, default));
    }

    [Fact]
    public async Task The_decision_is_kept_and_a_second_look_at_a_changed_base_does_not_change_it()
    {
        var s = await SeedAsync("r4");
        var again = UiContractSeed.DecideMachines(s.Handover, s.RunDir, Path.Combine(_tree, "nothing-here"));
        Assert.Equal(s.Decisions.Single().File, again.Single().File);
    }

    [Fact]
    public async Task A_repo_without_xstate_is_skipped_with_the_reason_and_nothing_is_written()
    {
        var s = await SeedAsync("r5", repo =>
        {
            var pkg = Path.Combine(repo, "package.json");
            File.WriteAllText(pkg, File.ReadAllText(pkg).Replace("\"xstate\": \"5.33.5\"", "\"other\": \"1.0.0\""));
            return Task.CompletedTask;
        });
        var d = Assert.Single(s.Decisions);
        Assert.Null(d.File);
        Assert.Contains("package.json has no xstate", d.Reason);
        Assert.False(File.Exists(Path.Combine(s.Integration, MachinePath)));
        Assert.Null(UiContractSeed.WithMachineFiles(s.Handover, s.RunDir).Ui.Single().MachineFile?.Value);
    }

    [Fact]
    public async Task A_page_on_the_base_that_builds_its_own_machine_is_skipped_with_the_reason()
    {
        var s = await SeedAsync("r6", repo =>
        {
            File.WriteAllText(Path.Combine(repo, "src", "BordereauxList.tsx"), "import { createMachine } from \"xstate\";\nconst m = createMachine({});\nexport const BordereauxList = () => null;\n");
            return Task.CompletedTask;
        });
        var d = Assert.Single(s.Decisions);
        Assert.Null(d.File);
        Assert.Contains("builds its own machine (src/BordereauxList.tsx)", d.Reason);
        Assert.False(File.Exists(Path.Combine(s.Integration, MachinePath)));
    }

    [Fact]
    public async Task An_apps_own_generated_files_are_not_touched_hashed_or_reported()
    {
        var s = await SeedAsync("r7", repo =>
        {
            Directory.CreateDirectory(Path.Combine(repo, "src", "api"));
            File.WriteAllText(Path.Combine(repo, "src", "api", "client.g.ts"), "export const x = 1;\n");
            return Task.CompletedTask;
        });
        var other = Path.Combine(s.Integration, "src", "api", "client.g.ts");
        Assert.Equal("export const x = 1;\n", File.ReadAllText(other));
        Assert.DoesNotContain("client.g.ts", await File.ReadAllTextAsync(Path.Combine(s.RunDir, "ui-baseline.json")));
        File.AppendAllText(other, "// the app regenerated it\n");
        Assert.Empty(await UiContractSeed.DriftAsync(s.Integration, s.RunDir, default));
    }

    // ---- the page check ----

    private async Task<(Handover Handover, UiScreen Screen)> ScreenAsync(bool withFile = true)
    {
        var o = Overlay();
        var h = UiHandoverDir.Create(machine: o["machine"], paths: o["paths"], overlays: new JsonArray("bordereaux-menu", "bordereaux-bulk"));
        var json = await HandoverInput.ResolveAsync(h.Dir, _state, default);
        var handover = Core.ParseHandover(await File.ReadAllTextAsync(json));
        var made = WithFile(handover, withFile);
        return (made, made.Ui.Single());
    }

    private static Handover WithFile(Handover h, bool on) => on ? UiMachineFile.hydrate(Core.ToList([Tuple.Create("bordereaux", Microsoft.FSharp.Core.FSharpOption<string>.Some(MachinePath), new UiMachineInfo(false, Microsoft.FSharp.Collections.FSharpList<string>.Empty))]), h) : h;

    private void Write(string rel, string text)
    {
        var p = Path.Combine(_tree, rel);
        Directory.CreateDirectory(Path.GetDirectoryName(p)!);
        File.WriteAllText(p, text);
    }

    private static List<PageFinding> MachineFindings(List<PageFinding>? all) =>
        all!.Where(f => f.Rule is "machine-import" or "own-machine").ToList();

    [Fact]
    public async Task A_page_that_imports_the_file_passes_the_machine_rules_and_the_generated_file_is_not_judged_by_the_others()
    {
        var (h, screen) = await ScreenAsync();
        Write(screen.File, "import { useMachine } from \"@xstate/react\";\nimport { machine } from \"./bordereaux.machine.g\";\nexport const BordereauxList = () => { useMachine(machine); return null; };\n");
        Write(MachinePath, UiMachineFile.generate(screen)!.Value.Item2);
        var all = UiPageStatic.Findings(h, screen, _tree);
        Assert.Empty(MachineFindings(all));
        Assert.DoesNotContain(all!, f => f.File is not null && f.File.EndsWith(".machine.g.ts"));
    }

    [Fact]
    public async Task A_page_that_ignores_the_file_fails_and_is_told_what_to_import()
    {
        var (h, screen) = await ScreenAsync();
        Write(screen.File, "export const BordereauxList = () => null;\n");
        var f = Assert.Single(MachineFindings(UiPageStatic.Findings(h, screen, _tree)));
        Assert.Equal("machine-import", f.Rule);
        Assert.Contains("from \"./bordereaux.machine.g\"", f.Detail);
    }

    [Fact]
    public async Task A_page_that_builds_its_own_machine_fails_and_is_told_what_to_delete()
    {
        var (h, screen) = await ScreenAsync();
        Write(screen.File, "import { createMachine } from \"xstate\";\nimport { machine } from \"./bordereaux.machine.g\";\nconst mine = createMachine({});\nexport const BordereauxList = () => null;\n");
        var f = Assert.Single(MachineFindings(UiPageStatic.Findings(h, screen, _tree)));
        Assert.Equal("own-machine", f.Rule);
        Assert.Contains("Delete it", f.Detail);
    }

    private const string Gauge = "import { createMachine } from \"xstate\";\nexport const gauge = createMachine({ initial: \"on\", states: { on: {} } });\nexport const Gauge = () => null;\n";
    private const string PageWithGauge = "import { machine } from \"./bordereaux.machine.g\";\nimport { Gauge } from \"./Gauge\";\nexport const BordereauxList = () => { Gauge(); return null; };\n";

    [Fact]
    public async Task A_component_that_already_built_its_own_machine_on_the_base_is_not_the_agents_doing_but_a_new_one_is()
    {
        var s = await SeedAsync("r8", repo =>
        {
            File.WriteAllText(Path.Combine(repo, "src", "Gauge.tsx"), Gauge);
            return Task.CompletedTask;
        });
        var d = Assert.Single(s.Decisions);
        Assert.Equal(["src/Gauge.tsx"], d.BaseOwn);
        Assert.Contains("src/Gauge.tsx", await File.ReadAllTextAsync(Path.Combine(s.RunDir, "ui-machine.json"))); // kept for a resume
        var h = UiContractSeed.WithMachineFiles(s.Handover, s.RunDir);
        var screen = h.Ui.Single();
        Assert.Equal(["src/Gauge.tsx"], screen.MachineInfo!.Value.BaseOwn);
        Write("src/BordereauxList.tsx", PageWithGauge);
        Write("src/Gauge.tsx", Gauge);
        Assert.Empty(MachineFindings(UiPageStatic.Findings(h, screen, _tree)));
        // the same import of a component that is new in the run is flagged
        Write("src/Dial.tsx", Gauge.Replace("Gauge", "Dial"));
        Write("src/BordereauxList.tsx", PageWithGauge.Replace("Gauge", "Dial"));
        var f = Assert.Single(MachineFindings(UiPageStatic.Findings(h, screen, _tree)));
        Assert.Equal(("own-machine", "src/Dial.tsx"), (f.Rule, f.File));
        // a base file that built a machine does not excuse the page itself
        Write("src/BordereauxList.tsx", "import { createMachine } from \"xstate\";\nimport { machine } from \"./bordereaux.machine.g\";\nconst m = createMachine({});\n");
        Assert.Equal("src/BordereauxList.tsx", Assert.Single(MachineFindings(UiPageStatic.Findings(h, screen, _tree))).File);
    }

    [Fact]
    public async Task A_decision_from_an_older_run_without_the_new_fields_reads_as_empty()
    {
        var s = await SeedAsync("r9");
        await File.WriteAllTextAsync(Path.Combine(s.RunDir, "ui-machine.json"), "[{\"Screen\":\"bordereaux\",\"File\":\"" + MachinePath + "\",\"Reason\":\"generated\"}]");
        var h = UiContractSeed.WithMachineFiles(s.Handover, s.RunDir);
        var screen = h.Ui.Single();
        Assert.False(screen.MachineInfo!.Value.NoLibrary);
        Assert.Empty(screen.MachineInfo.Value.BaseOwn);
        Write("src/BordereauxList.tsx", PageWithGauge);
        Write("src/Gauge.tsx", Gauge);
        Assert.Equal("src/Gauge.tsx", Assert.Single(MachineFindings(UiPageStatic.Findings(h, screen, _tree))).File);
    }

    [Fact]
    public async Task A_repo_without_xstate_is_recorded_as_data_and_its_brief_says_not_to_add_it()
    {
        var s = await SeedAsync("r10", repo =>
        {
            var pkg = Path.Combine(repo, "package.json");
            File.WriteAllText(pkg, File.ReadAllText(pkg).Replace("\"xstate\": \"5.33.5\"", "\"other\": \"1.0.0\""));
            return Task.CompletedTask;
        });
        Assert.True(Assert.Single(s.Decisions).NoLibrary);
        var screen = UiContractSeed.WithMachineFiles(s.Handover, s.RunDir).Ui.Single();
        Assert.True(screen.MachineInfo!.Value.NoLibrary);
        var brief = UiBrief.sectionWith(Core.ToList([screen, .. s.Handover.Ui.Skip(1)]), Core.ToList([screen]))!.Value;
        Assert.Contains("do not import `xstate` or `@xstate/react`", brief);
        Assert.DoesNotContain("useMachine", brief);
        // the same run's other repos are unaffected: a library repo keeps the file
        var lib = await SeedAsync("r11");
        Assert.False(Assert.Single(lib.Decisions).NoLibrary);
    }

    [Fact]
    public async Task A_screen_without_a_file_is_judged_as_before()
    {
        var (h, plain) = await ScreenAsync(withFile: false);
        Write(plain.File, "import { createMachine } from \"xstate\";\nconst mine = createMachine({});\nexport const BordereauxList = () => null;\n");
        Assert.Empty(MachineFindings(UiPageStatic.Findings(h, plain, _tree)));
    }

    // ---- the briefs, the import graph ----

    [Fact]
    public async Task The_planner_is_told_the_files_exist_and_are_never_written_and_hears_nothing_when_there_are_none()
    {
        var (h, _) = await ScreenAsync();
        var (none, _) = await ScreenAsync(withFile: false);
        var text = UiGeneratedTestsBrief.MachineFileSection(h)!;
        Assert.Contains(MachinePath, text);
        Assert.Contains("never put one in a task's `writes` or `testWrites`", text);
        Assert.Null(UiGeneratedTestsBrief.MachineFileSection(none));
    }

    [Fact]
    public void An_import_of_the_generated_file_is_not_a_coupling_edge()
    {
        var report = """
            {"modules":[
              {"source":"src/pages/a.tsx","dependencies":[
                {"resolved":"src/pages/a.machine.g.ts","coreModule":false,"couldNotResolve":false,"dependencyTypes":["local"]},
                {"resolved":"src/pages/b.ts","coreModule":false,"couldNotResolve":false,"dependencyTypes":["local"]}]}]}
            """;
        var edge = Assert.Single(TsImportEdges.Parse(report));
        Assert.Equal("src/pages/b.ts", edge.Target);
    }

    public void Dispose()
    {
        Directory.Delete(_state, recursive: true);
        Directory.Delete(_tree, recursive: true);
    }
}
