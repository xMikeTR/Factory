using Factory.Core;
using Microsoft.FSharp.Collections;
using Microsoft.FSharp.Core;

namespace Factory.S2;

/// The static `data-ui-id` / import / raw-value check of a page file, judged against the page's spec and the specs of the popups it hosts.
/// Needs no browser, so it runs twice: in the verify step of the task that finishes the page (the writer gets the findings as retry
/// feedback) and on the integration branch (`UiPageCheck`, the backstop).
public static class UiPageStatic
{
    /// The code problems of one page screen's file under `root`; null when the file is not there.
    public static List<UiCodeProblem>? Problems(Handover handover, UiScreen screen, string root)
    {
        var full = Path.GetFullPath(Path.Combine(root, screen.File));
        if (!File.Exists(full)) return null;
        var popups = screen.Overlays.Select(o => handover.Ui.FirstOrDefault(x => x.Screen == o)).Where(x => x is not null).Select(x => x!).ToList();
        var manifests = screen.Components.Concat(popups.SelectMany(p => p.Components)).Select(c => c.Text).Distinct().ToList();
        var rootFull = Path.GetFullPath(root) + Path.DirectorySeparatorChar;
        FSharpOption<string> Read(string rel)
        {
            var p = Path.GetFullPath(Path.Combine(root, rel));
            return p.StartsWith(rootFull, StringComparison.Ordinal) && File.Exists(p) ? FSharpOption<string>.Some(File.ReadAllText(p)) : FSharpOption<string>.None;
        }
        var (code, unresolved) = UiPageIds.withPopupFiles(FuncConvert.FromFunc<string, FSharpOption<string>>(Read), screen.File, File.ReadAllText(full));
        return UiCodeCheck.checkPage(screen.Spec.Text, ListModule.OfSeq(popups.Select(p => p.Spec.Text)), unresolved, ListModule.OfSeq(manifests), code).ToList();
    }

    /// The task's own verify of the page it finishes: one failing outcome per page screen whose findings exist, none otherwise.
    /// Only the page's last writer is checked (`PageWriters.answerers`): an earlier writer hands over a page that is meant to be incomplete.
    /// A missing placement is left out: `UiGuard` owns it at this step, with its accept/restore decision; the integration check still fails on it.
    /// With several independent last writers none is checked here, because each would be judged before the others had written; the
    /// integration check still judges the finished page.
    public static VerifyOutcome? TaskOutcome(Handover handover, PlannedTask task, FSharpList<PlannedTask> plan, string worktree)
    {
        var lines = new List<string>();
        foreach (var screen in UiOverlay.pages(handover.Ui))
        {
            var owners = PageWriters.answerers(plan, screen.File);
            if (owners.Length != 1 || !owners.Head.Equals(task.Id)) continue;
            if (Problems(handover, screen, worktree)?.Where(p => p.Rule != "placement-missing").ToList() is not { Count: > 0 } found) continue;
            lines.Add($"Page {screen.File} (screen {screen.Screen}) does not match its spec:");
            lines.AddRange(found.Select(p => $"- {p.Rule}: {p.Detail}"));
        }
        return lines.Count == 0 ? null
            : new VerifyOutcome("ui page code", 1, 0, string.Join("\n", lines) + "\nFix the page (and the popup files it imports); this is the static check the integration step runs again.");
    }
}
