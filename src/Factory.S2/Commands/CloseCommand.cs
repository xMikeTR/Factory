using Factory.Harness.Registry;
using Factory.S2.Git;
using Factory.S2.Teams;
using static Factory.S2.CliOptions;
using static Factory.S2.ServiceWiring;

namespace Factory.S2;

/// factory-s2 close: a person merged a review-mode run's PR. Confirm the merge, run the suite on the merged commit, record it
/// so the registry closes the handover.
public static class CloseCommand
{
    public static async Task<int> RunAsync(CommandInput i)
    {
        var settings = FactorySettings.FromEnvironment(Required(i.Opts, "repo"), i.Opts.GetValueOrDefault("registry"), i.Opts.GetValueOrDefault("base"));
        var runId = Required(i.Opts, "run-id");
        var local = CodePrs.IsLocal();
        var host = CodePrs.Host(i.Opts, settings.Workspace.RepoPath, local);
        settings = RunCommands.WithSavedRepos(settings, runId); // a split run's repos were saved by `run`; the primary is the first of them
        using var services = Services(settings, runId, RunCommands.ProcessEnvironment(), new DryRunPullRequests(Path.Combine(settings.Workspace.StateDir, "runs", runId)));
        var branch = GitWorkspace.IntegrationBranch(runId);
        var split = services.IsSplit ? SplitOf(i.Opts, services, settings, branch, local) : null;
        var why = await RunClose.RecordAsync(services.Ledger, runId,
            ct => MergedAsync(host, split, settings, branch, ct),
            ct => CheckAsync(services, settings, runId, host is not null, split is not null, ct),
            i.Opts.GetValueOrDefault("by"), canState: host is null, CancellationToken.None, split is null ? null : split.NotMerged);
        if (why is null && Directory.Exists(settings.Workspace.RegistryPath))
            await RegistryProgress.SyncAsync(services.Ledger, settings.Workspace.RegistryPath, runId, HandoverRef.From(RunFiles.Handover(services.Settings, runId)), settings.Tasks.TaskLimits, CancellationToken.None);
        await i.Out.WriteLineAsync(why is null ? $"run {runId}: merge recorded; the handover is closed" : $"not recorded: {why}");
        // Complete (now or by an earlier close): its worktrees and local branches go; the ledger and run folder stay.
        if (await RunClose.CleanUpAsync(services.Ledger, split is not null ? services.RepoGits.Values : [services.Git], runId, CancellationToken.None))
            await i.Out.WriteLineAsync($"run {runId}: worktrees and local factory/{runId}/* branches removed");
        return why is null ? 0 : 1;
    }

    /// A split run is merged only when every repo's PR is.
    private static RunClose.SplitMerged SplitOf(Dictionary<string, string> opts, FactoryServices services, FactorySettings settings, string branch, bool local) =>
        new([.. SplitMerge.Order(services.RepoGits.Keys)
            .Select(n => new RunClose.RepoMerge(n, ct => MergedInRepoAsync(opts, services.RepoGits[n].RepoPath, settings.Workspace.BaseBranch, branch, local, ct)))]);

    private static async Task<string?> MergedInRepoAsync(Dictionary<string, string> opts, string repoPath, string baseBranch, string branch, bool local, CancellationToken ct) =>
        CodePrs.Host(opts, repoPath, local) is { } h
            ? await PullRequestMergedAsync(h, branch, ct)
            : await RunClose.BranchMergedAsync(repoPath, branch, baseBranch, ct);

    /// How the merge shows ("pr <url>", "<branch> in <base>"), or null when it cannot be seen.
    public static async Task<string?> MergedAsync(IMergedPullRequests? host, RunClose.SplitMerged? split, FactorySettings settings, string branch, CancellationToken ct)
    {
        if (split is not null) return await split.AllAsync(ct);
        return host is not null ? await PullRequestMergedAsync(host, branch, ct) : await RunClose.BranchMergedAsync(settings.Workspace.RepoPath, branch, settings.Workspace.BaseBranch, ct);
    }

    private static async Task<string?> PullRequestMergedAsync(IMergedPullRequests host, string branch, CancellationToken ct) =>
        await host.MergedPullRequestAsync(branch, ct) is { } url ? $"pr {url}" : null;

    /// The suite on the merged code. Merged on the PR host: the merged commit is origin's base, not the local one.
    private static async Task<RunClose.MergedCheck> CheckAsync(FactoryServices services, FactorySettings settings, string runId, bool onHost, bool split, CancellationToken ct)
    {
        if (split) return await RunClose.CheckMergedSplitAsync(services, runId, onHost, ct);
        if (onHost) await services.Git.FetchAsync(settings.Workspace.BaseBranch, ct);
        return await RunClose.CheckMergedAsync(services, runId, onHost ? $"origin/{settings.Workspace.BaseBranch}" : settings.Workspace.BaseBranch, ct);
    }
}
