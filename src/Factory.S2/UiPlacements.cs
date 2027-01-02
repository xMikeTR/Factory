using Factory.Core;
using Factory.S2.Git;
using Microsoft.FSharp.Collections;
using Microsoft.FSharp.Core;

namespace Factory.S2;

/// Where UI pages and popups live in the repos today, read at the edge for the plan check and the layout decision.
public static class UiPlacements
{
    /// The bound pages whose approved placements are not in the repo today (page file -> missing ids). Read here, at the edge;
    /// the plan check in Factory.Core takes the result as input.
    public static async Task<IReadOnlyDictionary<string, string[]>> PagesMissingPlacementsAsync(FactoryServices svc, Handover handover, string runId, CancellationToken ct)
    {
        var missing = new Dictionary<string, string[]>();
        var there = new Dictionary<GitWorkspace, HashSet<string>>();
        foreach (var s in UiOverlay.pages(handover.Ui))
        {
            var ids = await PlacementIdsAsync(svc, PageGit(svc, handover, s.File), runId, there, ct);
            var absent = UiCodeCheck.placementIds(s.Spec.Text).Where(id => !ids.Contains(id)).ToArray();
            if (absent.Length > 0) missing[s.File] = absent;
        }
        return missing;
    }

    /// The popup files of this run (their decided `Layout.Place`, one per file) that the plan has to build: the file is not on the base
    /// branch, or the popups' approved placements are not all in the repo, or a popup moves out of another file. A built file is left to
    /// the planner. Popups without a decided place (an older handover, layout "own") are not listed. Read here, at the edge.
    public static async Task<IReadOnlyList<PopupFile>> PopupFilesToBuildAsync(FactoryServices svc, Handover handover, string runId, CancellationToken ct)
    {
        var result = new List<PopupFile>();
        var there = new Dictionary<GitWorkspace, HashSet<string>>();
        var placed = handover.Ui.Where(s => s.Layout is { Value.Place: { } }).GroupBy(s => s.Layout!.Value.Place!.Value);
        foreach (var group in placed)
        {
            var file = group.Key;
            if (!PopupTasks.writable(handover, file)) continue; // no task could build it, so the planner is not told to
            var git = PageGit(svc, handover, file);
            var ids = await PlacementIdsAsync(svc, git, runId, there, ct);
            bool exists;
            await using (var baseline = await git.BaselineCheckoutAsync(runId, ct, svc.Settings.Workspace.BaseBranch))
                exists = File.Exists(Path.Combine(baseline.Path, file));
            var moved = group.Select(s => s.Layout!.Value.MovedFrom).FirstOrDefault(m => m is not null);
            var built = exists && group.All(s => UiCodeCheck.placementIds(s.Spec.Text).All(ids.Contains));
            if (built && moved is null) continue;
            var repo = svc.RepoGits.FirstOrDefault(kv => kv.Value == git).Key;
            result.Add(new PopupFile(file, ListModule.OfSeq(group.Select(s => s.Screen)),
                ListModule.OfSeq(handover.Ui.Where(h => group.Any(s => h.Overlays.Contains(s.Screen))).Select(h => h.File).Distinct()),
                repo is null ? FSharpOption<string>.None : FSharpOption<string>.Some(repo), moved));
        }
        return result;
    }

    /// Decides where each popup with a planned layout goes (once; kept in the run folder), reading each popup against the base branch of the
    /// repo that owns its planned file, by the rule the page check uses. Each repo is checked out once. A run that kept a decision reads it.
    public static async Task DecideLayoutsAsync(FactoryServices svc, string runId, CancellationToken ct)
    {
        var handover = RunFiles.Handover(svc.Settings, runId);
        var runDir = svc.Settings.Workspace.RunDir(runId);
        if (!handover.Ui.Any(s => s.Layout is not null)) return;
        if (File.Exists(Path.Combine(runDir, "ui-layout.json"))) { UiContractSeed.DecideLayouts(handover, runDir, ""); return; }
        var open = new Dictionary<GitWorkspace, (IAsyncDisposable Hold, string Path)>();
        try
        {
            foreach (var file in handover.Ui.Where(s => s.Layout is not null).Select(s => s.Layout!.Value.File).Distinct())
            {
                var git = PageGit(svc, handover, file);
                if (open.ContainsKey(git)) continue;
                var baseline = await git.BaselineCheckoutAsync(runId, ct, svc.Settings.Workspace.BaseBranch);
                open[git] = (baseline, baseline.Path);
            }
            UiContractSeed.DecideLayouts(handover, runDir, f => open[PageGit(svc, handover, f)].Path);
        }
        finally { foreach (var (hold, _) in open.Values) await hold.DisposeAsync(); }
    }

    /// Every placement id in the base branch of one repo, one scan per repo: every UI file, as the task gate reads its baseline, so placements in child components count.
    private static async Task<HashSet<string>> PlacementIdsAsync(FactoryServices svc, GitWorkspace git, string runId, Dictionary<GitWorkspace, HashSet<string>> there, CancellationToken ct)
    {
        if (there.TryGetValue(git, out var known)) return known;
        var (globs, testGlobs) = Quality.UiGate.Globs(svc.Settings.Verify.QualityPolicy?.Ui);
        await using var baseline = await git.BaselineCheckoutAsync(runId, ct, svc.Settings.Workspace.BaseBranch);
        var ids = Quality.UiInventory.Scan(baseline.Path, globs, testGlobs)
            .Where(i => i.Kind.Tag == UiItemKind.Tags.PlacementId).Select(i => i.Id).ToHashSet();
        there[git] = ids;
        return ids;
    }

    /// The workspace a page file lives in: the repo of the element whose code areas cover it, else the repo named Ui (where the
    /// integrated page check reads it), else the primary repo.
    internal static GitWorkspace PageGit(FactoryServices svc, Handover handover, string file) =>
        (AllowedEdges.owner(handover.Elements, Microsoft.FSharp.Core.FSharpOption<string>.None, file)?.Value.Repo?.Value is { } r && svc.RepoGits.TryGetValue(r, out var owned) ? owned : null)
        ?? svc.RepoGits.GetValueOrDefault("Ui") ?? svc.Git;

}
