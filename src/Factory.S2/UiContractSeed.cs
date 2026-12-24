using System.Text.Json;
using Factory.Core;
using Factory.Harness.Registry;
using Factory.S2.Git;
using Microsoft.FSharp.Collections;

namespace Factory.S2;

/// The ui: check's inputs, put on the integration branch once per run by the Factory (docs/ui-contract-verify.md §2): each screen's
/// spec, the component manifests, the approved pictures and the page test. The coding agent never writes them, and a later change to
/// any of them (or to the Vitest config or the preview helper they run through) is drift, caught before a check runs.
public static class UiContractSeed
{
    private const string BaselineFile = "ui-baseline.json";

    public static async Task SeedAsync(GitWorkspace git, string runId, string integration, Handover handover, string runDir, CancellationToken ct)
    {
        if (handover.Ui.IsEmpty || File.Exists(Path.Combine(runDir, BaselineFile))) return;
        var contract = Path.Combine(integration, "ui-contract");
        var written = new List<string>();
        async Task Put(string rel, string text)
        {
            var full = Path.Combine(integration, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            await File.WriteAllTextAsync(full, text, ct);
            written.Add(rel);
        }

        var overlayScreens = UiOverlay.names(handover.Ui);
        foreach (var screen in handover.Ui)
        {
            await Put($"ui-contract/specs/{screen.Screen}.json", screen.Spec.Text);
            foreach (var c in screen.Components.Concat(screen.ModalComponents))
                await Put($"ui-contract/manifests/{Path.GetFileName(c.Path)}", c.Text);
            // The template tells the implementer which layout to use; screens sharing one template write the same bytes to the same file.
            await Put($"ui-contract/templates/{Path.GetFileName(screen.Template.Path)}", screen.Template.Text);
            // The generated page and path tests: one source for what is seeded and what the planner's brief says is already tested (UiGeneratedTestsBrief).
            foreach (var (rel, text) in GeneratedTests(handover, screen, overlayScreens)) await Put(rel, text);

            // designc's scenario test for this screen, as written: the Factory never regenerates it, and it sits in the drift baseline with the page test.
            foreach (var sc in handover.ScenarioTests.Where(t => t.Screen == screen.Screen)) await Put(sc.Test.Path, sc.Test.Text);

            // The approved folder replaces whatever the repo held, so a stale picture cannot survive.
            var source = Path.Combine(runDir, "ui", "previews", screen.Screen);
            var target = Path.Combine(contract, "previews", screen.Screen);
            if (Directory.Exists(target)) Directory.Delete(target, recursive: true);
            if (Directory.Exists(source))
                foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
                {
                    var rel = Path.GetRelativePath(contract, Path.Combine(target, Path.GetRelativePath(source, file))).Replace('\\', '/');
                    var dest = Path.Combine(contract, rel);
                    Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                    File.Copy(file, dest, overwrite: true);
                    written.Add("ui-contract/" + rel);
                }
        }
        // The previews folder may also hold files the repo had committed for these screens: stage the whole folders.
        var folders = handover.Ui.Select(s => $"ui-contract/previews/{s.Screen}").ToList();
        await git.CommitPathsAsync(integration, [.. written.Where(w => !w.StartsWith("ui-contract/previews/")), .. folders],
            $"factory: seed ui contract for {runId}", ct);

        var baseline = Hashes(integration);
        await File.WriteAllTextAsync(Path.Combine(runDir, BaselineFile), JsonSerializer.Serialize(baseline), ct);
    }

    /// The page test and the path test the Factory generates for one screen, as (repo-relative path, text). Pure: seeding writes them and the
    /// planner's brief reads them, so what the brief says is tested is what is seeded.
    public static IEnumerable<(string Path, string Text)> GeneratedTests(Handover handover, UiScreen screen, IEnumerable<string> overlayScreens)
    {
        // A new-style overlay screen is built inside its page: it has no page of its own, so no page test; its spec, manifests and previews are still seeded.
        if (!overlayScreens.Contains(screen.Screen))
        {
            // With a state machine, a state only a failing write reaches is driven (UiDrive); without one the file is what it always was.
            var states = ListModule.OfSeq(UiSpecStates.ofSpec(screen.Spec.Text));
            yield return ($"ui-contract/tests/{screen.Screen}.page.test.tsx", screen.Paths.IsEmpty || screen.Machine is null
                ? UiPageTest.text(screen.Screen, screen.Component, screen.File, states)
                : UiPageTest.textForWith(UiRouteCheck.Ctx(handover, screen), screen.Screen, screen.Component, screen.File, states, screen.Spec.Text, screen.Paths));
        }

        // A screen with a state machine and test paths gets one generated test per path (docs/ui-state-graph.md); none without them.
        if (!screen.Paths.IsEmpty && screen.Machine is { Value: var combined } && UiOverlayPathTest.isCombined(combined))
            yield return ($"ui-contract/tests/{screen.Screen}.paths.page.test.tsx", UiOverlayPathTest.textWithRoutes(UiRouteCheck.Ctx(handover, screen), ListModule.OfSeq(handover.Ui.Select(u => u.Screen)), screen.Screen, screen.Component, screen.File, combined, screen.Paths));
        else if (!screen.Paths.IsEmpty && screen.Machine is { Value: var machine } && UiPathTest.initialOf(machine) is { Value: var initial })
            yield return ($"ui-contract/tests/{screen.Screen}.paths.page.test.tsx", UiPathTest.textForWith(UiRouteCheck.Ctx(handover, screen), screen.Screen, screen.Component, screen.File, initial, screen.Paths, screen.Spec.Text));
    }

    /// Repo-relative path to sha256 of every file the check relies on.
    public static SortedDictionary<string, string> Hashes(string integration)
    {
        var map = new SortedDictionary<string, string>(StringComparer.Ordinal);
        void Add(string full) => map[Path.GetRelativePath(integration, full).Replace('\\', '/')] =
            UiPreview.Sha256Hex(File.ReadAllBytes(full));
        foreach (var dir in new[] { "specs", "manifests", "templates", "previews", "tests", "preview" })
        {
            var d = Path.Combine(integration, "ui-contract", dir);
            if (Directory.Exists(d)) foreach (var f in Directory.EnumerateFiles(d, "*", SearchOption.AllDirectories)) Add(f);
        }
        foreach (var f in Directory.EnumerateFiles(integration, "vitest.config.*", SearchOption.TopDirectoryOnly)) Add(f);
        // The app's own registry and theme setup decide what a render looks like: a change during a run is drift.
        var top = Path.Combine(integration, "ui-contract");
        if (Directory.Exists(top))
            foreach (var pattern in new[] { "registry.*", "setup.*" })
                foreach (var f in Directory.EnumerateFiles(top, pattern, SearchOption.TopDirectoryOnly)) Add(f);
        return map;
    }

    /// Seeded files whose bytes still equal the baseline recorded at seeding; empty when none was recorded.
    public static async Task<HashSet<string>> UnchangedSeededAsync(string integration, string runDir, CancellationToken ct)
    {
        var path = Path.Combine(runDir, BaselineFile);
        if (!File.Exists(path)) return [];
        var baseline = JsonSerializer.Deserialize<Dictionary<string, string>>(await File.ReadAllTextAsync(path, ct))!;
        var now = Hashes(integration);
        return [.. baseline.Where(kv => now.TryGetValue(kv.Key, out var h) && h == kv.Value).Select(kv => kv.Key)];
    }

    /// Lines naming each modified, missing or added (previews only) file; empty when no baseline was recorded or nothing moved.
    public static async Task<IReadOnlyList<string>> DriftAsync(string integration, string runDir, CancellationToken ct)
    {
        var path = Path.Combine(runDir, BaselineFile);
        if (!File.Exists(path)) return [];
        var baseline = JsonSerializer.Deserialize<Dictionary<string, string>>(await File.ReadAllTextAsync(path, ct))!;
        return [.. UiBaseline.drift(MapModule.OfSeq(baseline.Select(kv => Tuple.Create(kv.Key, kv.Value))),
            MapModule.OfSeq(Hashes(integration).Select(kv => Tuple.Create(kv.Key, kv.Value))))];
    }
}
