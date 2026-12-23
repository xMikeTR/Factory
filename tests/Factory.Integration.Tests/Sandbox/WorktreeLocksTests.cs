using Factory.Harness.Sandbox;
using Xunit;

namespace Factory.Integration.Tests.Sandbox;

/// Two sandboxes on one worktree restore side by side in a run (the edge reads and the quality gate); npm rewrites node_modules in place, so they must take turns.
public class WorktreeLocksTests
{
    [Fact]
    public async Task Two_restores_on_one_worktree_never_overlap()
    {
        var dir = Path.Combine(Path.GetTempPath(), "wl-" + Guid.NewGuid().ToString("N"));
        var inside = 0;
        var worst = 0;
        async Task Restore(string path)
        {
            using var _ = await WorktreeLocks.EnterAsync(path, default);
            var now = Interlocked.Increment(ref inside);
            worst = Math.Max(worst, now);
            await Task.Delay(50);
            Interlocked.Decrement(ref inside);
        }
        await Task.WhenAll(Restore(dir), Restore(dir + Path.DirectorySeparatorChar), Restore(Path.Combine(dir, "..", Path.GetFileName(dir))));
        Assert.Equal(1, worst);
    }

    [Fact]
    public async Task Different_worktrees_restore_at_the_same_time()
    {
        var a = Path.Combine(Path.GetTempPath(), "wl-a-" + Guid.NewGuid().ToString("N"));
        var b = Path.Combine(Path.GetTempPath(), "wl-b-" + Guid.NewGuid().ToString("N"));
        using var first = await WorktreeLocks.EnterAsync(a, default);
        var second = WorktreeLocks.EnterAsync(b, default);
        Assert.True(second.IsCompletedSuccessfully || await Task.WhenAny(second, Task.Delay(2000)) == second);
        (await second).Dispose();
    }
}
