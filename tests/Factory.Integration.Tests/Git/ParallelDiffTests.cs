using Factory.Core;
using Factory.Integration.Tests.Support;
using Xunit;

namespace Factory.Integration.Tests.Git;

/// check_quality runs its parts side by side and several read the task's diff. Each read must answer in full whatever the others are
/// doing, and must leave the worktree's own index (what RevertPathsAsync asks "is this path tracked") exactly as it was.
[Collection(ProcessEnvCollection.Name)]
public class ParallelDiffTests
{
    [Fact]
    public async Task Many_diffs_and_change_lists_at_once_each_return_everything_and_the_real_index_is_untouched()
    {
        using var h = await TeamHarness.CreateAsync(new ScriptedChatClient(), new Limits(3, 2));
        var git = h.Services.Git;
        var wt = await git.EnsureTeamAsync(TeamHarness.RunId, "team-par", CancellationToken.None);
        await File.WriteAllTextAsync(Path.Combine(wt, "src/Fares.Data/Edited.cs"), "// to edit\n");
        await File.WriteAllTextAsync(Path.Combine(wt, "src/Fares.Data/Doomed.cs"), "// to delete\n");
        Assert.True(await git.CommitAllAsync(wt, "more files", CancellationToken.None));
        // Cut after the extra files, so they are part of what the task started from.
        var from = (await h.GitIn(wt, "rev-parse", "HEAD")).Output.Trim();
        await h.GitIn(h.Services.Git.IntegrationPath(TeamHarness.RunId), "merge", "-q", "--ff-only", from);

        await File.WriteAllTextAsync(Path.Combine(wt, "src/Fares.Data/Edited.cs"), "// edited\n");
        File.Delete(Path.Combine(wt, "src/Fares.Data/Doomed.cs"));
        File.Move(Path.Combine(wt, "src/Fares.Data/Booking.cs"), Path.Combine(wt, "src/Fares.Data/Reservation.cs"));
        await File.WriteAllTextAsync(Path.Combine(wt, "src/Fares.Data/Brand.cs"), "// brand new\n");

        var index = (await h.GitIn(wt, "rev-parse", "--path-format=absolute", "--git-path", "index")).Output.Trim();
        var indexBefore = await File.ReadAllBytesAsync(index);
        var listBefore = (await h.GitIn(wt, "ls-files", "-s")).Output;

        var calls = Enumerable.Range(0, 24).Select(i => Task.Run(async () => i % 2 == 0
            ? (Diff: await git.TaskDiffAsync(wt, TeamHarness.RunId, CancellationToken.None), Changes: (List<(string Path, string? From)>?)null)
            : (Diff: "", Changes: await git.TaskChangesAsync(wt, TeamHarness.RunId, CancellationToken.None)))).ToArray();
        var results = await Task.WhenAll(calls);

        foreach (var r in results.Where(r => r.Changes is null))
        {
            Assert.Contains("+++ b/src/Fares.Data/Brand.cs", r.Diff);      // new
            Assert.Contains("+// edited", r.Diff);                          // edited
            Assert.Contains("-// to delete", r.Diff);                       // deleted
            Assert.Contains("rename from src/Fares.Data/Booking.cs", r.Diff);             // moved
        }
        foreach (var r in results.Where(r => r.Changes is not null))
        {
            var changes = r.Changes!.OrderBy(c => c.Path, StringComparer.Ordinal).ToList();
            Assert.Equal(
                [("src/Fares.Data/Brand.cs", (string?)null), ("src/Fares.Data/Edited.cs", null), ("src/Fares.Data/Reservation.cs", "src/Fares.Data/Booking.cs")],
                changes);
        }

        Assert.Equal(indexBefore, await File.ReadAllBytesAsync(index));
        Assert.Equal(listBefore, (await h.GitIn(wt, "ls-files", "-s")).Output);
        Assert.False(File.Exists(index + ".lock"));
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(index)!, "index*").Where(f => f != index));
    }

    [Fact]
    public async Task A_diff_that_is_cancelled_or_fails_leaves_no_temporary_index_behind()
    {
        using var h = await TeamHarness.CreateAsync(new ScriptedChatClient(), new Limits(3, 2));
        var git = h.Services.Git;
        var wt = await git.EnsureTeamAsync(TeamHarness.RunId, "team-cancel", CancellationToken.None);
        await File.WriteAllTextAsync(Path.Combine(wt, "src/Fares.Data/Brand.cs"), "// brand new\n");
        var tmp = Directory.CreateTempSubdirectory("own-index").FullName;
        var before = Environment.GetEnvironmentVariable("TMPDIR");
        Environment.SetEnvironmentVariable("TMPDIR", tmp);
        try
        {
            for (var i = 0; i < 12; i++)
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(5 * i));
                try { await git.TaskDiffAsync(wt, TeamHarness.RunId, cts.Token); } catch (OperationCanceledException) { }
            }
            // A diff against a base that does not exist fails after the copy was made.
            await Assert.ThrowsAnyAsync<Exception>(() => git.TaskDiffAsync(Path.Combine(wt, "missing"), "no-such-run", CancellationToken.None));
            Assert.Empty(Directory.GetFileSystemEntries(tmp));
        }
        finally { Environment.SetEnvironmentVariable("TMPDIR", before); Directory.Delete(tmp, true); }
    }
}
