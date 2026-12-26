using System.Text;
using System.Text.RegularExpressions;
using Factory.Core;

namespace Factory.S2;

/// What the planner is told the Factory already tests for the screens of a handover, so it does not add a `manual` check that repeats one.
/// The list is read off the generated test files themselves (UiContractSeed.GeneratedTests, the files that get seeded), not written by hand.
public static partial class UiGeneratedTestsBrief
{
    [GeneratedRegex("""^\s*test\("([^"]+) (aria|pixels|placements)",""", RegexOptions.Multiline)]
    private static partial Regex PageTest();
    [GeneratedRegex("""^\s*(modalChecks|anchoredChecks|unsavedCheck)\("((?:[^"\\]|\\.)*)",""", RegexOptions.Multiline)]
    private static partial Regex Check();
    [GeneratedRegex("""^  test\("path \d+""", RegexOptions.Multiline)]
    private static partial Regex PathTest();

    public static string? Section(Handover handover)
    {
        if (handover.Ui.IsEmpty) return null;
        var overlayScreens = UiOverlay.names(handover.Ui);
        var sb = new StringBuilder();
        foreach (var screen in handover.Ui)
        {
            var lines = new List<string>();
            foreach (var (path, text) in UiContractSeed.GeneratedTests(handover, screen, overlayScreens))
            {
                var states = PageTest().Matches(text).Select(m => m.Groups[1].Value).Distinct().ToList();
                if (states.Count > 0)
                    lines.Add($"- Page test (`{path}`), in each state ({string.Join(", ", states.Select(s => $"`{s}`"))}): the rendered ARIA tree against the approved one, the pixels against the approved picture, and every placement.");
                var paths = PathTest().Count(text);
                if (paths > 0)
                    lines.Add($"- Path test (`{path}`): {paths} path(s) through the state machine, each step's trigger acted on and the state reached checked; a write request only from a step that commits.");
                var checks = Check().Matches(text).Select(m => (Kind: m.Groups[1].Value, State: m.Groups[2].Value)).ToList();
                foreach (var (kind, label) in new[] { ("modalChecks", "Modal overlay"), ("anchoredChecks", "Anchored overlay") })
                    foreach (var c in checks.Where(c => c.Kind == kind))
                        lines.Add(kind == "modalChecks"
                            ? $"- {label} {c.State}: dialog role and aria-modal, focus inside after it opens, focus held on Tab, Escape closes it with the page state unchanged."
                            : $"- {label} {c.State}: a click outside closes it with the page state unchanged.");
                var unsaved = checks.Where(c => c.Kind == "unsavedCheck").Select(c => c.State).ToList();
                if (unsaved.Count > 0)
                    lines.Add($"- Unsaved changes: a cancelable `beforeunload` (leaving the page) is prevented in the page state(s) {string.Join(", ", unsaved)}, and the path test asserts it is NOT prevented in any other page state.");
            }
            if (lines.Count == 0) continue;
            sb.AppendLine().AppendLine($"### Screen `{screen.Screen}`");
            foreach (var l in lines) sb.AppendLine(l);
        }
        if (sb.Length == 0) return null;
        return "## Already tested by the Factory (generated page tests; they run for every task that owns these screens)\n"
            + "A `manual` verify entry is only for what no command can check (a real database engine, a person judging a layout), and it must say why no command can. "
            + "Never add one for something listed here: it only stops the merge until a person answers it.\n"
            + sb;
    }

    /// What the planner is told about the generated state-machine files. Null when no screen has one, so the brief stays as it was.
    public static string? MachineFileSection(Handover handover)
    {
        var files = handover.Ui.Where(s => s.MachineFile is not null).Select(s => (s.Screen, File: s.MachineFile!.Value)).ToList();
        if (files.Count == 0) return null;
        return "## Generated state machines (written by the Factory before any task starts)\n"
            + "These files hold the approved state machine of a page. They exist already: no task creates, edits, renames or deletes them, so never put one in a task's `writes` or `testWrites`. "
            + "The page imports `machine` from its file (a task that writes the page can read the file); no task writes a state machine of its own.\n"
            + string.Join("\n", files.Select(f => $"- Screen `{f.Screen}`: `{f.File}`"))
            + "\n";
    }

    /// The popup files the plan must build, one task each (see PopupTasks). Null when there is none, so an older handover's brief is unchanged.
    public static string? PopupFilesSection(IEnumerable<PopupFile> files)
    {
        var list = files.ToList();
        if (list.Count == 0) return null;
        return "## Popup files to build (one task per file)\n"
            + "Each file below holds popups of a page and has to be built. Give each file exactly one task whose `writes` names that exact path (no glob that covers another of these files, and not the page task). "
            + "Small helpers beside it (for example `Stem*.tsx`) may be in the same task. The task of the page that hosts the popups must `dependsOn` it (directly or through other tasks) and must not write the file. The plan is rejected otherwise.\n"
            + string.Join("\n", list.Select(f => $"- `{f.File}`: popups {string.Join(", ", f.Popups.Select(p => $"`{p}`"))}; hosted by {string.Join(", ", f.Hosts.Select(h => $"`{h}`"))}"
                + (f.MovedFrom is { } old ? $"; the popup moves out of `{old.Value}`: this task moves it, so it may write both `{f.File}` and `{old.Value}`; delete the old file, or if a file the task may not write still imports it, leave it as a one-line re-export of the new file" : "")))
            + "\n";
    }
}
