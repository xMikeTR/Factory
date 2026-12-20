using Factory.Integration.Tests.Support;
using Factory.S2;
using Xunit;

namespace Factory.Integration.Tests.Workflow;

/// The gh CLI path against a fake `gh` that logs its arguments.
public class GhCliPullRequestsTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("ghcli-").FullName;
    public void Dispose() => Directory.Delete(_dir, recursive: true);

    [Fact]
    public async Task Auto_merge_is_pinned_to_the_commit_the_factory_evaluated()
    {
        var log = Path.Combine(_dir, "calls.log");
        var script = Path.Combine(_dir, "gh");
        File.WriteAllText(script, $"#!/usr/bin/env bash\nprintf '%s\\x1f' \"$@\" >> '{log}'\n");
        Scripts.MakeExecutable(script);
        var gh = new GhCliPullRequests(_dir, script);

        for (var i = 0; i < 5; i++) // another test's fork can briefly hold a fresh script open (ETXTBSY)
        {
            try { await gh.EnableAutoMergeAsync("https://github.com/o/r/pull/7", "abc123", default); break; }
            catch (Exception) when (i < 4) { await Task.Delay(100); File.Delete(log); }
        }

        Assert.Equal(["pr", "merge", "https://github.com/o/r/pull/7", "--auto", "--squash", "--match-head-commit", "abc123"],
            File.ReadAllText(log).Split('\x1f', StringSplitOptions.RemoveEmptyEntries));
    }
}
