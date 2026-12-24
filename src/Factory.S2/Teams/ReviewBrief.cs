using Factory.Core;

namespace Factory.S2.Teams;

/// The brief the reviewer reads: the task brief, and for a task with no testWrites a note that its tests are frozen.
public static class ReviewBrief
{
    public static string Text(Handover handover, PlannedTask task, string brief)
    {
        if (!task.TestWrites.IsEmpty) return brief;
        var checks = task.Verify.Select(v => v switch
        {
            VerifyEntry.Automated { Item: var a } => a.Name,
            VerifyEntry.Manual { Item: var m } => $"{m.Name} (manual)",
            _ => "",
        }).Where(n => n.Length > 0);
        var screens = UiOverlay.pages(handover.Ui).Where(s => PageWriters.writes(s.File, task)).Select(s => s.Screen).Distinct();
        var note = TestPlan.frozenReviewNote(
            Microsoft.FSharp.Collections.ListModule.OfSeq(checks), Microsoft.FSharp.Collections.ListModule.OfSeq(screens));
        return brief.TrimEnd() + "\n\n" + note + "\n";
    }
}
