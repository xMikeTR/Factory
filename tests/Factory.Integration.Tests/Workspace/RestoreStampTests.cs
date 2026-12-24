using Factory.Harness.Sandbox;
using Xunit;

namespace Factory.Integration.Tests.Workspace;

public class RestoreStampTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("stamp").FullName;
    public void Dispose() => Directory.Delete(_dir, true);

    private static RestorePlan Plan(string stamp) => new([], [], ["web"], stamp);

    [Fact]
    public void Same_inputs_and_results_still_on_disk_is_current()
    {
        Directory.CreateDirectory(Path.Combine(_dir, "web", "node_modules"));
        RestoreStamp.Record(_dir, Plan("a"));
        Assert.True(RestoreStamp.IsCurrent(_dir, Plan("a")));
    }

    [Fact]
    public void Changed_inputs_are_not_current()
    {
        Directory.CreateDirectory(Path.Combine(_dir, "web", "node_modules"));
        RestoreStamp.Record(_dir, Plan("a"));
        Assert.False(RestoreStamp.IsCurrent(_dir, Plan("b")));
    }

    [Fact]
    public void Missing_results_are_not_current()
    {
        RestoreStamp.Record(_dir, Plan("a"));
        Assert.False(RestoreStamp.IsCurrent(_dir, Plan("a")));
    }

    [Fact]
    public void A_worktree_never_restored_is_not_current()
    {
        Directory.CreateDirectory(Path.Combine(_dir, "web", "node_modules"));
        Assert.False(RestoreStamp.IsCurrent(_dir, Plan("a")));
    }
}
