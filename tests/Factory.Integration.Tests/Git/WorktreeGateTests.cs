using Factory.Core;
using Factory.Integration.Tests.Support;
using Factory.S2.Git;
using Xunit;

namespace Factory.Integration.Tests.Git;

/// `git worktree add` writes its entry in .git/worktrees/<name>/ file by file; an add that lists the entries meanwhile fails with
/// "failed to read .git/worktrees/<name>/commondir". Every add, remove and prune of one repository takes turns.
[Collection(ProcessEnvCollection.Name)]
public class WorktreeGateTests
{
    [Fact]
    public async Task Many_team_worktrees_created_at_once_all_succeed_even_from_separate_workspaces_of_one_repository()
    {
        using var h = await TeamHarness.CreateAsync(new ScriptedChatClient(), new Limits(3, 2));
        var shared = h.Services.Git;
        // Two more workspaces over the same repository: the gate is keyed by the repository, not by the instance.
        var other = new GitWorkspace(shared.RepoPath, h.StateDir, "Other");
        var third = new GitWorkspace(shared.RepoPath, h.StateDir, "Third");
        await shared.EnsureIntegrationAsync(TeamHarness.RunId, "main", CancellationToken.None);

        var adds = Enumerable.Range(0, 12).SelectMany(i => new[]
        {
            Task.Run(() => shared.EnsureTeamAsync(TeamHarness.RunId, $"team-s{i}", CancellationToken.None)),
            Task.Run(() => other.EnsureTeamAsync(TeamHarness.RunId, $"team-o{i}", CancellationToken.None)),
            Task.Run(async () => { await using var b = await third.BaselineCheckoutAsync(TeamHarness.RunId, CancellationToken.None); return b.Path; }),
        }).ToArray();
        var paths = await Task.WhenAll(adds);

        Assert.Equal(36, paths.Length);
        Assert.All(Enumerable.Range(0, 12), i => Assert.True(Directory.Exists(shared.TeamPath(TeamHarness.RunId, $"team-s{i}"))));
        Assert.All(Enumerable.Range(0, 12), i => Assert.True(Directory.Exists(other.TeamPath(TeamHarness.RunId, $"team-o{i}"))));
    }

    [Fact]
    public async Task One_caller_waits_for_the_other_on_the_same_repository_and_different_repositories_do_not_wait()
    {
        using var a = await TeamHarness.CreateAsync(new ScriptedChatClient(), new Limits(3, 2));
        using var b = await TeamHarness.CreateAsync(new ScriptedChatClient(), new Limits(3, 2));
        var repo = a.Services.Git.RepoPath;

        await using var first = await WorktreeGate.EnterAsync(repo, CancellationToken.None);
        var sameRepo = WorktreeGate.EnterAsync(repo + Path.DirectorySeparatorChar, CancellationToken.None);
        var elsewhere = WorktreeGate.EnterAsync(b.Services.Git.RepoPath, CancellationToken.None);

        Assert.Same(elsewhere, await Task.WhenAny(sameRepo, elsewhere));
        await (await elsewhere).DisposeAsync();
        Assert.False(sameRepo.IsCompleted);

        await first.DisposeAsync();
        await (await sameRepo.WaitAsync(TimeSpan.FromSeconds(10))).DisposeAsync();
    }
}
