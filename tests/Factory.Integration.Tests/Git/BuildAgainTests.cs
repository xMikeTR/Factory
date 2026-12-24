using Factory.Core;
using Factory.Harness;
using Factory.Integration.Tests.Support;
using Factory.S2.Git;
using Xunit;

namespace Factory.Integration.Tests.Git;

/// "Build again": a change has one branch (change/<name>), and a new run id for the same change must be able to continue it
/// while an older, parked or stopped run still has it checked out.
[Collection(ProcessEnvCollection.Name)]
public sealed class BuildAgainTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("build-again").FullName;
    private readonly Func<string, string?> _changeOf = GitWorkspace.ChangeOf;
    private string Repo => Path.Combine(_root, "repo");
    private string State => Path.Combine(_root, "state");

    public BuildAgainTests() => GitWorkspace.ChangeOf = _ => "invoices";

    public void Dispose()
    {
        GitWorkspace.ChangeOf = _changeOf;
        try { Directory.Delete(_root, true); } catch (IOException) { }
    }

    private static async Task<string> GitOut(string dir, params string[] args)
    {
        var r = await ProcessRunner.RunAsync("git", args, dir, TimeSpan.FromSeconds(30));
        Assert.True(r.Succeeded, "git " + string.Join(' ', args) + "\n" + r.Tail());
        return r.Output.Trim();
    }

    private async Task<GitWorkspace> NewRepoAsync()
    {
        Directory.CreateDirectory(Repo);
        await File.WriteAllTextAsync(Path.Combine(Repo, "readme.txt"), "base\n");
        await GitOut(Repo, "init", "-q", "-b", "main");
        await GitOut(Repo, "config", "user.name", "factory-test");
        await GitOut(Repo, "config", "user.email", "factory-test@localhost");
        await GitOut(Repo, "add", "-A");
        await GitOut(Repo, "commit", "-qm", "base");
        return new GitWorkspace(Repo, State);
    }

    [Fact]
    public async Task A_new_run_continues_the_change_branch_of_a_stopped_run_and_nothing_of_the_old_run_is_lost()
    {
        var git = await NewRepoAsync();
        var a = await git.EnsureIntegrationAsync("run-a", "main", default);
        await File.WriteAllTextAsync(Path.Combine(a, "built.txt"), "built by run-a\n");
        Assert.True(await git.CommitAllAsync(a, "work of run-a", default));
        await File.WriteAllTextAsync(Path.Combine(a, "unsaved.txt"), "not committed\n");
        var tip = await GitOut(a, "rev-parse", "HEAD");

        var b = await git.EnsureIntegrationAsync("run-b", "main", default);

        Assert.Equal("change/invoices", await GitOut(b, "rev-parse", "--abbrev-ref", "HEAD"));
        Assert.Equal(tip, await GitOut(b, "rev-parse", "HEAD"));                      // run-b continues where run-a stopped
        Assert.Equal("built by run-a\n", File.ReadAllText(Path.Combine(b, "built.txt")));
        Assert.Equal("not committed\n", File.ReadAllText(Path.Combine(a, "unsaved.txt"))); // run-a's loose work is still there
        Assert.Equal(tip, await GitOut(a, "rev-parse", "HEAD"));                       // and its checkout still points at its last commit
    }

    [Fact]
    public async Task The_older_run_says_in_plain_words_that_the_newer_run_took_the_branch_over()
    {
        var git = await NewRepoAsync();
        var a = await git.EnsureIntegrationAsync("run-a", "main", default);
        await File.WriteAllTextAsync(Path.Combine(a, "unsaved.txt"), "not committed\n");
        await git.EnsureIntegrationAsync("run-b", "main", default);

        var e = await Assert.ThrowsAsync<FactoryRejectedException>(() => git.EnsureIntegrationAsync("run-a", "main", default));
        var text = e.Message + "\n" + string.Join('\n', e.Errors);
        Assert.Contains("run-a", text);
        Assert.Contains("run-b", text);
        Assert.Contains("change/invoices", text);
        Assert.Contains("--run-id run-b", text);
        Assert.Contains("unsaved.txt", text); // what is left in its folder, so the person can take it
    }

    [Fact]
    public async Task A_run_that_is_still_alive_is_never_taken_from_and_the_message_names_it()
    {
        var git = await NewRepoAsync();
        var a = await git.EnsureIntegrationAsync("run-a", "main", default);
        using var alive = RunLiveness.Hold(Path.Combine(State, "runs", "run-a"));
        Assert.NotNull(alive);

        var e = await Assert.ThrowsAsync<FactoryRejectedException>(() => git.EnsureIntegrationAsync("run-b", "main", default));
        Assert.Contains("run-a", e.Message + string.Join('\n', e.Errors));
        Assert.Contains("still running", e.Message + string.Join('\n', e.Errors));
        Assert.Equal("change/invoices", await GitOut(a, "rev-parse", "--abbrev-ref", "HEAD")); // untouched
        Assert.False(Directory.Exists(git.IntegrationPath("run-b")));
    }

    [Fact]
    public async Task A_run_whose_process_has_ended_is_not_alive()
    {
        var runDir = Path.Combine(State, "runs", "run-a");
        Assert.False(RunLiveness.IsAlive(runDir));
        using (RunLiveness.Hold(runDir)) Assert.True(RunLiveness.IsAlive(runDir));
        Assert.False(RunLiveness.IsAlive(runDir));
    }

    [Fact]
    public async Task A_branch_checked_out_in_the_persons_own_folder_is_refused_and_left_alone()
    {
        var git = await NewRepoAsync();
        await GitOut(Repo, "checkout", "-q", "-b", "change/invoices");

        var e = await Assert.ThrowsAsync<FactoryRejectedException>(() => git.EnsureIntegrationAsync("run-b", "main", default));
        Assert.Contains(Repo, e.Message + string.Join('\n', e.Errors));
        Assert.Contains("change/invoices", e.Message + string.Join('\n', e.Errors));
        Assert.Equal("change/invoices", await GitOut(Repo, "rev-parse", "--abbrev-ref", "HEAD"));
    }

    [Fact]
    public async Task An_older_run_whose_folder_was_deleted_by_hand_does_not_block_a_new_run()
    {
        var git = await NewRepoAsync();
        var a = await git.EnsureIntegrationAsync("run-a", "main", default);
        await File.WriteAllTextAsync(Path.Combine(a, "built.txt"), "x\n");
        Assert.True(await git.CommitAllAsync(a, "work", default));
        Directory.Delete(a, true);

        var b = await git.EnsureIntegrationAsync("run-b", "main", default);
        Assert.True(File.Exists(Path.Combine(b, "built.txt")));
    }
}
