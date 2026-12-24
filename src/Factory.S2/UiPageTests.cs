using Factory.Core;
using Microsoft.FSharp.Collections;

namespace Factory.S2;

/// Which generated page tests belong to which task: the ones of a page the task writes are judged by the task's own checks
/// (the page check and, for the page's last writer, the paths test), so the pass-to-pass check leaves them out.
public static class UiPageTests
{
    /// Glob of every generated page test of a screen: `<screen>.page`, `.paths.page`, `.scenarios.page`, `.replay.page`.
    public static string Glob(string screen) => $"**/ui-contract/tests/{screen}.*page.test.tsx";

    /// The page screens whose file the task writes, as globs for `vitest related --exclude`. Nothing for a handover without a ui.
    public static List<string> Excludes(Handover handover, PlannedTask task) =>
        UiOverlay.pages(handover.Ui).Where(s => PageWriters.writes(s.File, task)).Select(s => Glob(s.Screen)).Distinct().ToList();

    /// The page screens with a paths test whose file this task is the only last writer of (the same rule as `UiPageStatic.TaskOutcome`).
    public static List<UiScreen> SoleLastWriterPages(Handover handover, PlannedTask task, FSharpList<PlannedTask> plan) =>
        UiOverlay.pages(handover.Ui)
            .Where(s => s.Paths.Length > 0 && s.Machine is not null)
            .Where(s => PageWriters.answerers(plan, s.File) is { Length: 1 } owners && owners.Head.Equals(task.Id))
            .ToList();
}
