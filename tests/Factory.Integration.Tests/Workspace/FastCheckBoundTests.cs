using Factory.Harness;
using Factory.Harness.Sandbox;
using Xunit;

namespace Factory.Integration.Tests.Workspace;

public class FastCheckBoundTests
{
    [Fact]
    public async Task A_part_that_ignores_the_token_is_still_bounded_by_the_budget()
    {
        var stuck = new TaskCompletionSource<IReadOnlyList<string>>();
        var started = DateTime.UtcNow;
        var text = await FastCheck.RunAsync([new("quality", _ => stuck.Task)], TimeSpan.FromMilliseconds(200), default);
        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(5));
        Assert.Contains("not run: quality took more than", text);
        stuck.SetResult([]);
    }

    [Fact]
    public async Task Setup_time_does_not_use_the_checking_budget()
    {
        var part = new FastCheck.Part("quality", async _ =>
        {
            using (SetupWatch.Current!.Enter()) await Task.Delay(700);
            return ["- A.cs:3 F: Cyclomatic 9"];
        });
        var text = await FastCheck.RunAsync([part], TimeSpan.FromMilliseconds(300), default);
        Assert.Equal("- A.cs:3 F: Cyclomatic 9", text);
    }

    [Fact]
    public async Task Setup_has_a_limit_of_its_own_and_the_message_says_calling_again_will_not_help()
    {
        var stuck = new TaskCompletionSource<IReadOnlyList<string>>();
        var part = new FastCheck.Part("ts-current", async _ =>
        {
            using (SetupWatch.Current!.Enter()) return await stuck.Task;
        });
        var text = await FastCheck.RunAsync([part], TimeSpan.FromSeconds(3), default, setupLimit: TimeSpan.FromMilliseconds(300));
        Assert.Contains("still being set up", text);
        Assert.Contains("will not help", text);
        Assert.Contains("declare_done", text);
        stuck.SetResult([]);
    }

    [Fact]
    public async Task Every_not_run_message_names_the_way_out()
    {
        var text = await FastCheck.RunAsync([new("namespaces", async ct => { await Task.Delay(Timeout.InfiniteTimeSpan, ct); return []; })], TimeSpan.FromMilliseconds(100), default);
        Assert.Contains("Calling check_quality again will not help: call declare_done", text);
    }
}
