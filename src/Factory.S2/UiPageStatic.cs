using Factory.Core;
using Microsoft.FSharp.Collections;
using Microsoft.FSharp.Core;

namespace Factory.S2;

/// The static `data-ui-id` / import / raw-value check of a page file, judged against the page's spec and the specs of the popups it hosts.
/// Needs no browser, so it runs twice: in the verify step of the task that finishes the page (the writer gets the findings as retry
/// feedback) and on the integration branch (`UiPageCheck`, the backstop).
public static class UiPageStatic
{
    /// The findings of one page screen's file under `root`; null when the file is not there. Style, import, raw-element and uncatalogued
    /// rules are judged file by file (the page and each popup file it reaches) and name the file; ids and placements read the joined text.
    public static List<PageFinding>? Findings(Handover handover, UiScreen screen, string root, List<string>? reached = null)
    {
        var full = Path.GetFullPath(Path.Combine(root, screen.File));
        if (!File.Exists(full)) return null;
        var popups = screen.Overlays.Select(o => handover.Ui.FirstOrDefault(x => x.Screen == o)).Where(x => x is not null).Select(x => x!).ToList();
        var manifests = Manifests(screen).Concat(popups.SelectMany(Manifests)).Distinct().ToList();
        var rootFull = Path.GetFullPath(root) + Path.DirectorySeparatorChar;
        FSharpOption<string> Read(string rel)
        {
            var p = Path.GetFullPath(Path.Combine(root, rel));
            return p.StartsWith(rootFull, StringComparison.Ordinal) && File.Exists(p) ? FSharpOption<string>.Some(File.ReadAllText(p)) : FSharpOption<string>.None;
        }
        var (files, unresolved) = UiPageIds.reachedFiles(FuncConvert.FromFunc<string, FSharpOption<string>>(Read), screen.File, File.ReadAllText(full));
        reached?.AddRange(files.Select(f => f.Item1.Replace('\\', '/')));
        var joined = string.Join("\n", files.Select(f => f.Item2));
        var list = UiCodeCheck.checkPage(screen.Spec.Text, ListModule.OfSeq(popups.Select(p => p.Spec.Text)), unresolved, ListModule.OfSeq(manifests), joined)
            .Where(p => !PageRuleModule.isPerFile(p.Rule)).Select(p => new PageFinding(p.Rule, p.Detail, null, null)).ToList();
        foreach (var (file, code) in files.Where(f => !UiMachineFile.isGenerated(f.Item1))) list.AddRange(UiPageFindings.OfFile(file, code, manifests));
        list.AddRange(UiLayoutCheck.ForPage(handover, screen, root, files.Select(f => (f.Item1, f.Item2))));
        // A page the Factory gave a machine file must use it and build no other machine.
        if (screen.MachineFile is { } machineFile)
            list.AddRange(UiMachineFile.check(FuncConvert.FromFunc<string, FSharpOption<string>>(Read), screen.MachineInfo is { } mi ? mi.Value.BaseOwn : FSharpList<string>.Empty, screen.File, machineFile.Value, File.ReadAllText(full))
                .Select(f => new PageFinding(f.Rule, f.Detail, f.File, f.Line is { } l ? l.Value : null)));
        return list;
    }

    /// The manifests that count as catalogued for a screen: its components and the modal components its popup carries.
    public static IEnumerable<string> Manifests(UiScreen s) => s.Components.Concat(s.ModalComponents).Select(c => c.Text);

    /// The code problems of one page screen's file under `root` (findings as rule and detail, the file in the detail); null when the file is not there.
    public static List<UiCodeProblem>? Problems(Handover handover, UiScreen screen, string root) =>
        Findings(handover, screen, root)?.Select(f => new UiCodeProblem(f.Rule, f.Where + f.Detail)).ToList();

    /// Every finding the task itself answers for: the pages it finishes (their own file and the popup files they reach) and the popup files
    /// it wrote (`UiPopupFiles`, only the ones no such page already judged). A missing placement is left out: `UiGuard` owns it at this step.
    /// Only the page's last writer is checked (`PageWriters.answerers`): an earlier writer hands over a page that is meant to be incomplete.
    /// With several independent last writers none is checked here, because each would be judged before the others had written; the
    /// integration check still judges the finished page.
    public static List<(UiScreen? Screen, PageFinding Finding)> TaskFindings(Handover handover, PlannedTask task, FSharpList<PlannedTask> plan, string worktree, IEnumerable<string>? written = null)
    {
        var list = new List<(UiScreen?, PageFinding)>();
        var judged = new HashSet<string>(StringComparer.Ordinal);
        foreach (var screen in UiOverlay.pages(handover.Ui))
        {
            var owners = PageWriters.answerers(plan, screen.File);
            if (owners.Length != 1 || !owners.Head.Equals(task.Id)) continue;
            var reached = new List<string>();
            if (Findings(handover, screen, worktree, reached) is not { } found) continue;
            judged.UnionWith(reached);
            list.AddRange(found.Where(f => f.Rule != PageRuleModule.name(PageRule.PlacementMissing)).Select(f => ((UiScreen?)screen, f)));
        }
        if (written is not null) list.AddRange(UiPopupFiles.Findings(handover, task, written, worktree, judged));
        // The popup files this task writes: missing and the import rules (the page's own findings above already carry all four for its popups).
        foreach (var f in UiLayoutCheck.ForTask(handover, task, worktree))
            if (!list.Any(x => x.Item2.Rule == f.Rule && x.Item2.File == f.File && x.Item2.Detail == f.Detail)) list.Add(((UiScreen?)null, f));
        // A popup two pages host is found through both pages: say it once.
        return list.GroupBy(x => PageRuleModule.isLayout(x.Item2.Rule) ? (x.Item2.Rule, x.Item2.File, x.Item2.Detail) : (Guid.NewGuid().ToString(), (string?)null, "")).Select(g => g.First()).ToList();
    }

    /// The findings as the retry feedback says them: per page screen or popup file, one line each, the file and line in the line.
    public static string Describe(IEnumerable<(UiScreen? Screen, PageFinding Finding)> findings)
    {
        var lines = new List<string>();
        foreach (var group in findings.GroupBy(f => f.Screen is { } s ? "page:" + s.File : "popup:" + f.Finding.File))
        {
            var first = group.First();
            lines.Add(first.Screen is { } screen
                ? $"Page {screen.File} (screen {screen.Screen}) does not match its spec:"
                : $"Popup file {first.Finding.File} does not follow the page rules:");
            lines.AddRange(group.Select(f => $"- {f.Finding.Rule}: {f.Finding.Where}{f.Finding.Detail}"));
        }
        return string.Join("\n", lines);
    }

    /// The task's own verify of the page it finishes and the popups it wrote: one failing outcome when findings exist, none otherwise.
    public static VerifyOutcome? TaskOutcome(Handover handover, PlannedTask task, FSharpList<PlannedTask> plan, string worktree, IEnumerable<string>? written = null) =>
        TaskFindings(handover, task, plan, worktree, written) is { Count: > 0 } found
            ? new VerifyOutcome("ui page code", 1, 0, Describe(found) + "\nFix the files named above; this is the static check the integration step runs again.")
            : null;
}
