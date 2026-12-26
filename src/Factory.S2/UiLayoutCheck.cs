using System.Text.Json;
using Factory.Core;
using Microsoft.FSharp.Collections;
using Microsoft.FSharp.Core;

namespace Factory.S2;

/// Where each popup's component is and what its file imports, against the file the run decided for it (`UiScreen.Layout.Place`): the rules
/// popup-missing, popup-misplaced, popup-imports-page and popup-imports-popup. Findings name the file that must be fixed (for a fault in a
/// helper, the helper that holds the offending import). A false finding costs more than a missed one, so every doubt stays silent: a popup
/// with no place, a file no task may write or that is a test or mock, an export that cannot be read, an import that cannot be resolved.
public static class UiLayoutCheck
{
    public static bool HasPlaces(Handover handover) => handover.Ui.Any(s => PlaceOf(s) is not null);

    private static string? PlaceOf(UiScreen s) => s.Layout is { Value.Place: { } place } ? place.Value.Replace('\\', '/') : null;

    private static bool Judgeable(string file) =>
        UiPopupFiles.CodeExtensions.Contains(Path.GetExtension(file)) && !UiPopupFiles.NotJudged.IsMatch(file);

    /// The popups of the handover with a place this check may judge: overlay screens whose file is code, not a test, not a page, and writable.
    private static List<(UiScreen Screen, string Place)> Placed(Handover handover, IEnumerable<UiScreen> from)
    {
        var overlays = UiOverlay.names(handover.Ui);
        var pages = UiOverlay.pages(handover.Ui).Select(p => p.File.Replace('\\', '/')).ToHashSet();
        return from.Where(s => overlays.Contains(s.Screen)).Select(s => (Screen: s, Place: PlaceOf(s)))
            .Where(x => x.Place is not null && Judgeable(x.Place) && !pages.Contains(x.Place) && PopupTasks.writable(handover, x.Place))
            .Select(x => (x.Screen, x.Place!)).ToList();
    }

    private static string? RepoOf(Handover handover, string file) =>
        AllowedEdges.owner(handover.Elements, FSharpOption<string>.None, file)?.Value.Repo?.Value;

    /// All four rules for the popups one page hosts. `reached` is the page's file and the files it reaches that carry a `data-ui-id` (the
    /// page check's own walk), where a popup built in the wrong file is looked for. A popup in another repo than the page is left alone:
    /// its file is not under this root.
    public static List<PageFinding> ForPage(Handover handover, UiScreen page, string root, IEnumerable<(string Path, string Text)> reached)
    {
        var hosted = page.Overlays.Distinct().Select(o => handover.Ui.FirstOrDefault(x => x.Screen == o)).Where(x => x is not null).Select(x => x!);
        var pageRepo = RepoOf(handover, page.File);
        var popups = Placed(handover, hosted).Where(p => RepoOf(handover, p.Place) == pageRepo).ToList();
        return Check(handover, popups, root, reached.Select(r => (r.Path.Replace('\\', '/'), r.Text)).ToList());
    }

    /// Missing and the import rules for the popups whose file this task writes; never asks about popups other tasks build.
    public static List<PageFinding> ForTask(Handover handover, PlannedTask task, string root)
    {
        // Paths are repo-relative, so another repo's task may write a path of the same name: it does not answer for this popup.
        var taskRepo = AllowedEdges.taskRepo(handover.Elements, task)?.Value;
        var mine = Placed(handover, handover.Ui)
            .Where(p => (taskRepo is null || RepoOf(handover, p.Place) is not { } r || r == taskRepo))
            .Where(p => task.Writes.Any(w => Factory.Core.Core.Matches(w, p.Place)) && !task.TestWrites.Any(w => Factory.Core.Core.Matches(w, p.Place))).ToList();
        return Check(handover, mine, root, null);
    }

    /// `holders` (null: not asked) are the files a misplaced popup is looked for in; null skips the misplaced rule.
    private static List<PageFinding> Check(Handover handover, List<(UiScreen Screen, string Place)> popups, string root, List<(string Path, string Text)>? holders)
    {
        var found = new List<PageFinding>();
        if (popups.Count == 0) return found;
        var rootFull = Path.GetFullPath(root) + Path.DirectorySeparatorChar;
        FSharpOption<string> Read(string rel)
        {
            var p = Path.GetFullPath(Path.Combine(root, rel));
            return p.StartsWith(rootFull, StringComparison.Ordinal) && File.Exists(p) ? FSharpOption<string>.Some(File.ReadAllText(p)) : FSharpOption<string>.None;
        }
        var readFn = FuncConvert.FromFunc<string, FSharpOption<string>>(Read);
        var pageFiles = UiOverlay.pages(handover.Ui).Select(p => p.File.Replace('\\', '/')).ToHashSet();
        var allPlaces = handover.Ui.Select(PlaceOf).Where(p => p is not null).Select(p => p!).ToHashSet();

        foreach (var group in popups.GroupBy(p => (p.Place, p.Screen.Component)))
        {
            var (place, comp) = group.Key;
            var names = string.Join(", ", group.Select(g => $"'{g.Screen.Screen}'"));
            var text = Read(place) is { } t ? t.Value : null;
            var state = text is null ? ExportState.NoExport : UiPopupLayout.exportState(comp, text);
            if (state.IsNoExport)
            {
                var wrong = holders is null ? [] : holders.Where(h => h.Path != place && Judgeable(h.Path) && PopupTasks.writable(handover, h.Path)
                    && UiPopupLayout.declares(comp, h.Text) && UiPopupLayout.carriesIds(Ids(group.First().Screen), h.Text)).Select(h => h.Path).Distinct().ToList();
                if (wrong.Count > 0)
                    foreach (var w in wrong)
                        found.Add(new PageFinding(PageRuleModule.name(PageRule.PopupMisplaced),
                            $"popup {names} ({comp}) is built here, but it belongs in {place}: move it there, export it by that name and import it where it is used", w, null));
                else
                    found.Add(new PageFinding(PageRuleModule.name(PageRule.PopupMissing),
                        $"popup {names} ({comp}) must be built in {place}, but " + (text is null ? "that file does not exist" : $"that file does not export {comp}") + $": build it there and export it as {comp}", place, null));
            }
            // A popup that moved: the file it left must no longer declare it (gone, or a re-export of the new file, is fine).
            if (group.Select(g => g.Screen.Layout!.Value.MovedFrom).FirstOrDefault(m => m is not null) is { } movedFrom)
            {
                var old = movedFrom.Value.Replace('\\', '/');
                if (old != place && Judgeable(old) && PopupTasks.writable(handover, old) && RepoOf(handover, old) == RepoOf(handover, place)
                    && !found.Any(f => f.Rule == PageRuleModule.name(PageRule.PopupMisplaced) && f.File == old)
                    && Read(old) is { } oldText && UiPopupLayout.declares(comp, oldText.Value))
                    found.Add(new PageFinding(PageRuleModule.name(PageRule.PopupMisplaced),
                        $"popup {names} ({comp}) moved to {place} but {old} still declares it: delete it there, or make {old} a one-line re-export of {place}", old, null));
            }
            if (text is null) continue;
            var others = allPlaces.Where(p => p != place).ToHashSet();
            var (reached, _) = UiPageIds.walkLocal(readFn, FuncConvert.FromFunc<string, bool>(p => pageFiles.Contains(p) || others.Contains(p)), place, text);
            foreach (var (path, _, chainList) in reached)
            {
                var chain = chainList.ToArray();
                var isPage = pageFiles.Contains(path);
                if (!isPage && !others.Contains(path)) continue;
                var via = chain.Length > 2 ? " through " + string.Join(" -> ", chain.Skip(1).Take(chain.Length - 2)) : "";
                var offender = chain[^2];
                if (!Judgeable(offender) || !PopupTasks.writable(handover, offender)) continue;
                found.Add(new PageFinding(PageRuleModule.name(isPage ? PageRule.PopupImportsPage : PageRule.PopupImportsPopup),
                    $"popup {names} ({comp}) in {place} imports " + (isPage ? "the page " : "another popup's file ") + path + via
                    + ": a popup does not import its page or another popup (a type-only import counts); move what it needs into a helper", offender, null));
            }
        }
        return found.GroupBy(f => (f.Rule, f.File, f.Detail)).Select(g => g.First()).ToList();
    }

    private static FSharpList<string> Ids(UiScreen popup)
    {
        try
        {
            using var doc = JsonDocument.Parse(popup.Spec.Text);
            return ListModule.OfSeq(UiPageIds.placements(doc.RootElement).Select(p => p.Item1).Distinct().ToList());
        }
        catch (JsonException) { return FSharpList<string>.Empty; }
    }
}
