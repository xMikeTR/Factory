using System.Text.Json;
using Factory.Core;
using Factory.Harness.Registry;
using Factory.S2.Git;
using Microsoft.FSharp.Collections;
using Microsoft.FSharp.Core;

namespace Factory.S2;

/// The ui: check's inputs, put on the integration branch once per run by the Factory (docs/ui-contract-verify.md §2): each screen's
/// spec, the component manifests, the approved pictures and the page test. The coding agent never writes them, and a later change to
/// any of them (or to the Vitest config or the preview helper they run through) is drift, caught before a check runs.
public static class UiContractSeed
{
    private const string BaselineFile = "ui-baseline.json";
    private const string MachineDecisionFile = "ui-machine.json";
    private const string LayoutDecisionFile = "ui-layout.json";

    /// Where a popup with a planned layout goes (`UiLayout.decide`): `File` is the file to use, `MovedFrom` the file it is in today when a shared plan means moving it.
    public sealed record LayoutDecision(string Screen, string File, string? MovedFrom);

    /// The run's decision about popup files, made once from the base branch `checkout` and kept in the run folder like the machine decision:
    /// a resume reads it and never decides again. Empty when no popup has a layout.
    public static IReadOnlyList<LayoutDecision> DecideLayouts(Handover handover, string runDir, string checkout) =>
        DecideLayouts(handover, runDir, _ => checkout);

    /// The same, for a split project: `checkoutFor` gives the base-branch checkout of the repo that owns a popup's planned file.
    public static IReadOnlyList<LayoutDecision> DecideLayouts(Handover handover, string runDir, Func<string, string> checkoutFor)
    {
        var path = Path.Combine(runDir, LayoutDecisionFile);
        if (File.Exists(path)) return JsonSerializer.Deserialize<List<LayoutDecision>>(File.ReadAllText(path))!;
        var made = new List<LayoutDecision>();
        var pageFiles = UiOverlay.pages(handover.Ui).Select(p => p.File).Where(f => f.Length > 0).ToList();
        foreach (var popup in handover.Ui.Where(s => s.Layout is not null))
        {
            var plan = popup.Layout!.Value;
            var checkout = checkoutFor(plan.File);
            var holders = Directory.Exists(checkout) ? UiPopupFiles.Holders(popup, pageFiles, checkout) : [];
            var exists = Directory.Exists(checkout) && File.Exists(Path.Combine(checkout, plan.File));
            var (file, moved) = UiLayout.decide(plan.File, plan.Shared, exists, ListModule.OfSeq(holders));
            made.Add(new LayoutDecision(popup.Screen, file, moved is { } m ? m.Value : null));
        }
        if (made.Count == 0) return made;
        Directory.CreateDirectory(runDir);
        File.WriteAllText(path, JsonSerializer.Serialize(made));
        return made;
    }

    /// The handover with each popup's place set from the run's kept layout decision; unchanged for a run that kept none (an older run).
    public static Handover WithLayoutPlaces(Handover handover, string runDir)
    {
        var path = Path.Combine(runDir, LayoutDecisionFile);
        if (!File.Exists(path)) return handover;
        var decided = JsonSerializer.Deserialize<List<LayoutDecision>>(File.ReadAllText(path))!
            .Select(d => Tuple.Create(d.Screen, d.File, d.MovedFrom is null ? FSharpOption<string>.None : FSharpOption<string>.Some(d.MovedFrom)));
        return UiLayout.hydrate(ListModule.OfSeq(decided), handover);
    }

    /// Which page screens got a generated machine file (`File`), or were skipped and why (`Reason`, for people only). `NoLibrary`: the repo has no
    /// XState. `BaseOwn`: repo files that already built their own machine on the base branch. A file written by an older run lacks the last two:
    /// they read as false and empty.
    public sealed record MachineDecision(string Screen, string? File, string Reason, bool NoLibrary = false, List<string>? BaseOwn = null);

    /// The run's decision about generated machine files (`UiMachineFile`), made once and kept in the run folder: read from `checkout`, the repo
    /// as the base branch has it, the first time it is asked (the planner's brief, or the seed), and the same afterwards, so a resume never
    /// decides again. Empty when no page has a machine.
    public static IReadOnlyList<MachineDecision> DecideMachines(Handover handover, string runDir, string checkout)
    {
        var path = Path.Combine(runDir, MachineDecisionFile);
        if (File.Exists(path)) return JsonSerializer.Deserialize<List<MachineDecision>>(File.ReadAllText(path))!;
        FSharpOption<string> Read(string rel)
        {
            var full = Path.GetFullPath(Path.Combine(checkout, rel));
            return full.StartsWith(Path.GetFullPath(checkout) + Path.DirectorySeparatorChar, StringComparison.Ordinal) && File.Exists(full)
                ? FSharpOption<string>.Some(File.ReadAllText(full)) : FSharpOption<string>.None;
        }
        var files = Directory.Exists(checkout)
            ? Directory.EnumerateFiles(checkout, "*", SearchOption.AllDirectories)
                .Select(f => Path.GetRelativePath(checkout, f).Replace('\\', '/'))
                .Where(f => !f.StartsWith(".git/", StringComparison.Ordinal) && !f.Split('/').Contains("node_modules"))
                .Where(f => f.EndsWith(".ts", StringComparison.Ordinal) || f.EndsWith(".tsx", StringComparison.Ordinal)).ToList()
            : [];
        var made = UiMachineFile.decide(FuncConvert.FromFunc<string, FSharpOption<string>>(Read), ListModule.OfSeq(files), handover.Ui)
            .Select(d => new MachineDecision(d.Screen, d.File is { } f ? f.Value : null, d.Reason, d.NoLibrary, d.BaseOwn.ToList())).ToList();
        if (made.Count == 0) return made;
        Directory.CreateDirectory(runDir);
        File.WriteAllText(path, JsonSerializer.Serialize(made));
        return made;
    }

    /// The decision as the run kept it; empty for a run that made none (an older run, or no page with a machine).
    private static List<MachineDecision> KeptDecisions(string runDir)
    {
        var path = Path.Combine(runDir, MachineDecisionFile);
        return File.Exists(path) ? JsonSerializer.Deserialize<List<MachineDecision>>(File.ReadAllText(path))! : [];
    }

    /// The handover with each screen's machine file set from the run's kept decision.
    public static Handover WithMachineFiles(Handover handover, string runDir)
    {
        var decided = KeptDecisions(runDir)
            .Select(d => Tuple.Create(d.Screen, d.File is null ? FSharpOption<string>.None : FSharpOption<string>.Some(d.File),
                new UiMachineInfo(d.NoLibrary, ListModule.OfSeq(d.BaseOwn ?? []))))
            .ToList();
        return decided.Count == 0 ? handover : UiMachineFile.hydrate(ListModule.OfSeq(decided), handover);
    }

    private static IEnumerable<string> MachineFiles(string runDir) => KeptDecisions(runDir).Where(d => d.File is not null).Select(d => d.File!);

    /// Seeds once per run; returns the machine-file decisions it applied (empty when it did nothing).
    public static async Task<IReadOnlyList<MachineDecision>> SeedAsync(GitWorkspace git, string runId, string integration, Handover handover, string runDir, CancellationToken ct)
    {
        if (handover.Ui.IsEmpty || File.Exists(Path.Combine(runDir, BaselineFile))) return [];
        var decisions = DecideMachines(handover, runDir, integration);
        DecideLayouts(handover, runDir, integration);
        handover = WithLayoutPlaces(WithMachineFiles(handover, runDir), runDir);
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

            // The page's state machine, generated from the approved design; seeded in the same commit and held in the baseline like the tests.
            if (screen.MachineFile is not null && UiMachineFile.generate(screen) is { Value: var gen })
                await Put(gen.Item1, gen.Item2);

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

        var baseline = Hashes(integration, MachineFiles(runDir));
        await File.WriteAllTextAsync(Path.Combine(runDir, BaselineFile), JsonSerializer.Serialize(baseline), ct);
        return decisions;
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
    /// `machineFiles`: the generated machine files this run seeded (repo-relative); only these, never an app's other `*.g.ts` files.
    public static SortedDictionary<string, string> Hashes(string integration, IEnumerable<string>? machineFiles = null)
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
        foreach (var rel in machineFiles ?? [])
            if (File.Exists(Path.Combine(integration, rel))) Add(Path.Combine(integration, rel));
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
        var now = Hashes(integration, MachineFiles(runDir));
        return [.. baseline.Where(kv => now.TryGetValue(kv.Key, out var h) && h == kv.Value).Select(kv => kv.Key)];
    }

    /// Lines naming each modified, missing or added (previews only) file; empty when no baseline was recorded or nothing moved.
    public static async Task<IReadOnlyList<string>> DriftAsync(string integration, string runDir, CancellationToken ct)
    {
        var path = Path.Combine(runDir, BaselineFile);
        if (!File.Exists(path)) return [];
        var baseline = JsonSerializer.Deserialize<Dictionary<string, string>>(await File.ReadAllTextAsync(path, ct))!;
        return [.. UiBaseline.drift(MapModule.OfSeq(baseline.Select(kv => Tuple.Create(kv.Key, kv.Value))),
            MapModule.OfSeq(Hashes(integration, MachineFiles(runDir)).Select(kv => Tuple.Create(kv.Key, kv.Value))))];
    }
}
