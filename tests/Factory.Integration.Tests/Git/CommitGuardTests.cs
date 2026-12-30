using System.Diagnostics;
using Factory.S2.Git;
using Xunit;

namespace Factory.Integration.Tests.Git;

/// The "commit first" guard ignores the registry's append-only ledger/ when the registry is inside the repo, and still names real changes.
public sealed class CommitGuardTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "cg-" + Guid.NewGuid().ToString("N"));

    public void Dispose() { try { Directory.Delete(_root, true); } catch (IOException) { } catch (UnauthorizedAccessException) { } }

    private static readonly string[] Identity = ["-c", "user.name=t", "-c", "user.email=t@example.test"];

    private static void Git(string dir, params string[] args)
    {
        var psi = new ProcessStartInfo("git") { WorkingDirectory = dir, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in Identity.Concat(args)) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        p.StandardOutput.ReadToEnd(); p.StandardError.ReadToEnd();
        p.WaitForExit();
        Assert.Equal(0, p.ExitCode);
    }

    private string NewRepo(string registryRel)
    {
        var repo = Path.Combine(_root, "repo");
        var ledger = Path.Combine(repo, registryRel, "ledger");
        Directory.CreateDirectory(ledger);
        File.WriteAllText(Path.Combine(ledger, "checks.jsonl"), "{}\n");
        File.WriteAllText(Path.Combine(repo, "App.cs"), "class App {}\n");
        Git(repo, "init", "-q");
        Git(repo, "add", "-A");
        Git(repo, "commit", "-q", "-m", "init");
        return repo;
    }

    private static Task<List<string>> BlockedAsync(string repo, string? registry)
    {
        using var git = new GitWorkspace(repo, Path.Combine(repo, ".factory"));
        return CommitGuard.BlockingPathsAsync(git, repo, registry, default);
    }

    [Theory]
    [InlineData("")]
    [InlineData("reg")]
    public async Task A_ledger_only_change_does_not_block_when_the_registry_is_the_repo_or_inside_it(string registryRel)
    {
        var repo = NewRepo(registryRel);
        File.AppendAllText(Path.Combine(repo, registryRel, "ledger", "checks.jsonl"), "{\"a\":1}\n");
        File.WriteAllText(Path.Combine(repo, registryRel, "ledger", "new.jsonl"), "{}\n");

        Assert.Empty(await BlockedAsync(repo, Path.Combine(repo, registryRel)));
    }

    [Fact]
    public void A_ledger_record_never_blocks_even_when_the_registry_path_does_not_match()
    {
        var left = CommitGuard.Filter(["designs/reg/ledger/checks.jsonl", "ledger/pipeline.jsonl", "src/App.cs", "ledger/notes.md"], "/repo", "/elsewhere");
        Assert.Equal(["src/App.cs", "ledger/notes.md"], left);
    }

    [Fact]
    public async Task A_ledger_change_plus_a_code_file_blocks_and_the_message_names_the_code_file()
    {
        var repo = NewRepo("reg");
        File.AppendAllText(Path.Combine(repo, "reg", "ledger", "checks.jsonl"), "{\"a\":1}\n");
        File.AppendAllText(Path.Combine(repo, "App.cs"), "// edit\n");

        var blocked = await BlockedAsync(repo, Path.Combine(repo, "reg"));

        Assert.Equal(["App.cs"], blocked);
        var message = CommitGuard.Describe("the repo has uncommitted changes", blocked);
        Assert.Contains("App.cs", message);
        Assert.DoesNotContain("checks.jsonl", message);
    }

    [Fact]
    public async Task A_ledger_record_does_not_block_even_with_a_mismatched_or_missing_registry_but_code_still_does()
    {
        var repo = NewRepo("reg");
        File.AppendAllText(Path.Combine(repo, "reg", "ledger", "checks.jsonl"), "{\"a\":1}\n");
        Assert.Empty(await BlockedAsync(repo, Path.Combine(_root, "elsewhere")));
        Assert.Empty(await BlockedAsync(repo, null));

        File.AppendAllText(Path.Combine(repo, "App.cs"), "// edit\n");
        Assert.Equal(["App.cs"], await BlockedAsync(repo, null));
    }

    [Fact]
    public void Only_the_ledger_folder_is_dropped_and_git_paths_are_compared_as_given()
    {
        var repo = Path.Combine(_root, "r");
        var reg = Path.Combine(repo, "reg");
        // git prints `/`; a `\` in its output is part of a file name (Unix), so that file is not in the ledger and still blocks.
        Assert.Equal(["reg\\ledger\\b.jsonl", "reg/other.json", "reg/ledgerish/x"], CommitGuard.Filter(["reg/ledger/a.jsonl", "reg\\ledger\\b.jsonl", "reg/other.json", "reg/ledgerish/x"], repo, reg));
    }

    [Fact]
    public async Task A_file_moved_into_the_ledger_still_blocks_through_its_deleted_source()
    {
        var repo = NewRepo("reg");
        Git(repo, "mv", "App.cs", Path.Combine("reg", "ledger", "App.cs"));

        Assert.Equal(["App.cs"], await BlockedAsync(repo, Path.Combine(repo, "reg")));
    }

    [Fact]
    public async Task A_repo_folder_below_the_git_top_level_still_ignores_its_ledger()
    {
        var top = NewRepo(Path.Combine("app", "reg"));
        var app = Path.Combine(top, "app");
        File.AppendAllText(Path.Combine(app, "reg", "ledger", "checks.jsonl"), "{\"a\":1}\n");

        Assert.Empty(await BlockedAsync(app, Path.Combine(app, "reg")));
    }

    [Fact]
    public void The_message_lists_at_most_five_paths()
    {
        var m = CommitGuard.Describe("dirty", Enumerable.Range(1, 7).Select(i => $"f{i}.cs").ToList());
        Assert.Contains("f5.cs", m);
        Assert.DoesNotContain("f6.cs", m);
        Assert.Contains("2 more", m);
    }

    [Fact]
    public async Task A_registry_reached_through_a_symlink_still_ignores_its_ledger()
    {
        if (OperatingSystem.IsWindows()) return; // symlinks need extra rights there
        var repo = NewRepo("reg");
        var link = Path.Combine(_root, "reg-link");
        Directory.CreateSymbolicLink(link, Path.Combine(repo, "reg"));
        File.AppendAllText(Path.Combine(repo, "reg", "ledger", "checks.jsonl"), "{\"a\":1}\n");
        Assert.Empty(await BlockedAsync(repo, link));
    }

    [Fact]
    public void Control_characters_in_a_path_are_shown_escaped()
    {
        var text = CommitGuard.Describe("commit first", ["a\nb.cs", "c\u001b[2Jd.cs"]);
        Assert.Equal("commit first (a\\x0ab.cs, c\\x1b[2Jd.cs)", text);
    }
}
