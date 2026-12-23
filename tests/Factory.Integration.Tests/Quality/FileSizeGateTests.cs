using Factory.Core;
using Factory.Harness.Policy;
using Factory.Integration.Tests.Support;
using Factory.S2.Git;
using Factory.S2.Quality;
using Factory.S2.Teams;
using Xunit;

namespace Factory.Integration.Tests.Quality;

/// The file-size ratchet against a real git baseline: the integration branch, renames, generated files.
public class FileSizeGateTests
{
    private const int Limit = 5;
    private const string Dir = "src/Fares.Data/";

    private static string Lines(int n) => string.Concat(Enumerable.Range(1, n).Select(i => $"// line {i}\n"));

    private static async Task<(TeamHarness H, string Wt)> Team()
    {
        var h = await TeamHarness.CreateAsync(new ScriptedChatClient(), new Limits(3, 2));
        return (h, await h.Services.Git.EnsureTeamAsync(TeamHarness.RunId, "team-x", CancellationToken.None));
    }

    /// Puts files on the integration branch, so they are the baseline.
    private static async Task BaseAsync(TeamHarness h, string wt, params (string Path, int Lines)[] files)
    {
        foreach (var (path, n) in files) await File.WriteAllTextAsync(Path.Combine(wt, path), Lines(n));
        await h.Services.Git.CommitAllAsync(wt, "base", CancellationToken.None);
        await h.GitIn(h.Services.Git.IntegrationPath(TeamHarness.RunId), "merge", "--ff-only", GitWorkspace.TeamBranch(TeamHarness.RunId, "team-x"));
    }

    private static Task<IReadOnlyList<FileSizeViolation>> JudgeAsync(TeamHarness h, string wt, params string[] generated) =>
        FileSizeGate.EvaluateAsync(h.Services.Git, wt, TeamHarness.RunId, Limit, generated, CancellationToken.None);

    private static void Write(string wt, string path, int lines) => File.WriteAllText(Path.Combine(wt, path), Lines(lines));

    [Fact]
    public async Task A_new_file_over_the_limit_is_blocked_and_one_at_the_limit_is_not()
    {
        var (h, wt) = await Team();
        using var _ = h;
        Write(wt, Dir + "Big.cs", Limit + 1);
        Write(wt, Dir + "Edge.cs", Limit);

        var v = Assert.Single(await JudgeAsync(h, wt));
        Assert.Equal((Dir + "Big.cs", FileSizeKind.NewOver, Limit + 1), (v.File.Path, v.Kind, v.File.Lines));
        Assert.True(v.File.Base is null);
    }

    [Fact]
    public async Task A_file_at_the_limit_at_base_may_not_cross_it_and_one_already_over_may_shrink_or_stay_but_not_grow()
    {
        var (h, wt) = await Team();
        using var _ = h;
        await BaseAsync(h, wt, (Dir + "AtLimit.cs", Limit), (Dir + "Over.cs", 9), (Dir + "Shrinks.cs", 9), (Dir + "Stays.cs", 9));
        Write(wt, Dir + "AtLimit.cs", Limit + 1);
        Write(wt, Dir + "Over.cs", 10);
        Write(wt, Dir + "Shrinks.cs", 7);

        var found = (await JudgeAsync(h, wt)).ToDictionary(v => v.File.Path, v => (v.Kind, v.File.Base?.Value));

        Assert.Equal(2, found.Count);
        Assert.Equal((FileSizeKind.Crossed, (int?)Limit), found[Dir + "AtLimit.cs"]);
        Assert.Equal((FileSizeKind.Grew, (int?)9), found[Dir + "Over.cs"]);
    }

    [Fact]
    public async Task A_moved_file_keeps_its_old_size_as_its_baseline()
    {
        var (h, wt) = await Team();
        using var _ = h;
        await BaseAsync(h, wt, (Dir + "Old.cs", 9));
        File.Move(Path.Combine(wt, Dir + "Old.cs"), Path.Combine(wt, Dir + "Moved.cs"));

        Assert.Empty(await JudgeAsync(h, wt)); // over the limit, but not bigger than it was: a move is not growth

        Write(wt, Dir + "Moved.cs", 10);
        var v = Assert.Single(await JudgeAsync(h, wt));
        Assert.Equal((Dir + "Moved.cs", FileSizeKind.Grew, 9), (v.File.Path, v.Kind, v.File.Base!.Value));
    }

    [Fact]
    public async Task Generated_data_and_other_languages_are_not_measured_and_tests_and_typescript_are()
    {
        var (h, wt) = await Team();
        using var _ = h;
        Directory.CreateDirectory(Path.Combine(wt, "web"));
        Directory.CreateDirectory(Path.Combine(wt, "tests/Fares.Data.Tests"));
        Write(wt, Dir + "Api.cs", 20);               // named by the codegen manifest
        Write(wt, Dir + "notes.md", 20);             // not a source language
        Write(wt, Dir + "data.json", 20);            // data
        Write(wt, "package-lock.json", 20);          // lock file
        Write(wt, "web/Page.tsx", 20);               // TypeScript
        Write(wt, "tests/Fares.Data.Tests/BigTests.cs", 20); // tests count

        var paths = (await JudgeAsync(h, wt, Dir + "Api.cs")).Select(v => v.File.Path).Order().ToList();

        Assert.Equal(["tests/Fares.Data.Tests/BigTests.cs", "web/Page.tsx"], paths);
    }

    [Fact]
    public async Task The_brief_tells_the_limit_and_lists_files_near_it_before_the_agent_writes()
    {
        var (h, _) = await Team();
        using var _ = h;
        var task = Plans.Task("T-001");

        var brief = Briefs.Task(h.Handover, task, task.Writes, null, null, null, fileLimit: 1000, nearLimit: ["- src/Fares.Data/Big.cs: 1107 lines, over the limit already; it may not grow, so put new code in a new file"]);
        var plain = Briefs.Task(h.Handover, task, task.Writes, null, null, null);

        Assert.Contains("may not be over 1000 lines", brief.Stable);
        Assert.Contains("src/Fares.Data/Big.cs: 1107 lines", brief.Turn);
        Assert.DoesNotContain("File size", plain.Text);
    }
}
