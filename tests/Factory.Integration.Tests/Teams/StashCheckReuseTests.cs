using Factory.Core;
using Factory.Harness;
using Factory.Integration.Tests.Support;
using Factory.S2.Teams;
using Xunit;
using static Factory.Integration.Tests.Support.ScriptedChatClient;

namespace Factory.Integration.Tests.Teams;

using Core = Factory.Core.Core;

/// The stash check is skipped only when the stashed tree, the checks and the lockfiles are the same by content, and only for an answer
/// that was a real one.
public sealed class StashCheckReuseTests
{
    private readonly string _out = Directory.CreateTempSubdirectory("stash-reuse-out-").FullName;
    private string Count => Path.Combine(_out, "count");
    private int Runs => File.Exists(Count) ? File.ReadAllLines(Count).Length : 0;

    private PlannedTask Task(string exit = "1", string name = "check") => Plans.Task("T-1", Plans.Auto(name, $"echo x >> {Count}; exit {exit}"));

    private static async Task<TeamHarness> HarnessAsync() => await TeamHarness.CreateAsync(new ScriptedChatClient(Say("x")), new Limits(8, 3));

    private static Task<List<VerifyOutcome>> Run(StashCheckReuse reuse, TeamHarness h, PlannedTask task, int attempt) =>
        reuse.RunAsync(h.Services, TeamHarness.RunId, "team-T-1", task, attempt, h.Repo, default);

    [Fact]
    public async Task The_same_stashed_tree_checks_and_lockfile_run_once_and_the_reuse_is_in_the_ledger()
    {
        using var h = await HarnessAsync();
        var reuse = new StashCheckReuse();
        var first = await Run(reuse, h, Task(), 1);
        var second = await Run(reuse, h, Task(), 2);

        Assert.Equal(1, Runs);
        Assert.Equal(first, second);
        var row = Assert.Single(h.Rows(LedgerKinds.Verify), e => e.Stage == "stash_check_reuse");
        Assert.Equal("reused", row.Outcome);
        Assert.Contains("\"reused_from_attempt\":1", row.Payload);
    }

    [Fact]
    public async Task A_changed_test_file_runs_the_check_again()
    {
        using var h = await HarnessAsync();
        var reuse = new StashCheckReuse();
        await Run(reuse, h, Task(), 1);
        await File.WriteAllTextAsync(Path.Combine(h.Repo, "tests", "Fares.Data.Tests", "new_test.sh"), "exit 1\n");
        await Run(reuse, h, Task(), 2);
        await File.WriteAllTextAsync(Path.Combine(h.Repo, "tests", "Fares.Data.Tests", "new_test.sh"), "exit 2\n");
        await Run(reuse, h, Task(), 3);

        Assert.Equal(3, Runs);
        Assert.DoesNotContain(h.Rows(LedgerKinds.Verify), e => e.Stage == "stash_check_reuse");
    }

    [Fact]
    public async Task A_changed_lockfile_runs_the_check_again()
    {
        using var h = await HarnessAsync();
        var reuse = new StashCheckReuse();
        await File.WriteAllTextAsync(Path.Combine(h.Repo, "package-lock.json"), "{\"a\":1}");
        await Run(reuse, h, Task(), 1);
        await File.WriteAllTextAsync(Path.Combine(h.Repo, "package-lock.json"), "{\"a\":2}");
        await Run(reuse, h, Task(), 2);

        Assert.Equal(2, Runs);
    }

    [Fact]
    public async Task A_changed_check_command_runs_again()
    {
        using var h = await HarnessAsync();
        var reuse = new StashCheckReuse();
        await Run(reuse, h, Task(), 1);
        await Run(reuse, h, Task(exit: "2"), 2);

        Assert.Equal(2, Runs);
    }

    [Fact]
    public async Task An_environmental_failure_is_never_reused()
    {
        using var h = await HarnessAsync();
        var reuse = new StashCheckReuse();
        await Run(reuse, h, Task(exit: "127"), 1);
        await Run(reuse, h, Task(exit: "127"), 2);

        Assert.Equal(2, Runs);
    }

    [Fact]
    public void A_refusal_a_timeout_and_an_environmental_failure_are_not_answers_to_keep()
    {
        var red = new VerifyOutcome("a", 1, 0, "1 failed");
        Assert.True(StashCheckReuse.Reusable([red]));
        Assert.False(StashCheckReuse.Reusable([RestoreRefusal.outcome(Core.ToList(["no"]))]));
        Assert.False(StashCheckReuse.Reusable([red, new VerifyOutcome("b", 124, 0, "")]));
        Assert.False(StashCheckReuse.Reusable([new VerifyOutcome("c", 1, 0, "error NU1301: unable to load the service index")]));
        Assert.False(StashCheckReuse.Reusable([]));
    }
}
