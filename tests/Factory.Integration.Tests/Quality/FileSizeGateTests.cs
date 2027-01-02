using Factory.Core;
using Factory.Harness.Policy;
using Factory.Integration.Tests.Support;
using Factory.S2.Git;
using Factory.S2.Quality;
using Factory.S2.Teams;
using Xunit;

namespace Factory.Integration.Tests.Quality;

using Core = Factory.Core.Core;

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
    public async Task A_task_is_judged_against_its_own_base_not_a_file_a_sibling_grew_after_the_cut()
    {
        var (h, wt) = await Team();
        using var _ = h;
        await BaseAsync(h, wt, (Dir + "Shared.cs", 9));
        var git = h.Services.Git;
        var sibling = await git.EnsureTeamAsync(TeamHarness.RunId, "team-a", CancellationToken.None);
        Write(sibling, Dir + "Shared.cs", 30);
        Assert.True(await git.CommitAllAsync(sibling, "sibling grew it", CancellationToken.None));
        await git.MergeTeamAsync(TeamHarness.RunId, "team-a", CancellationToken.None);
        Write(wt, Dir + "Shared.cs", 10); // grows 9 -> 10 over the limit; the integration tip's 30 would hide it

        var v = Assert.Single(await JudgeAsync(h, wt));
        Assert.Equal((Dir + "Shared.cs", FileSizeKind.Grew, 10, (int?)9), (v.File.Path, v.Kind, v.File.Lines, v.File.Base?.Value));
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

    // Baseline and new size are counted by one rule (FileSizeModule.countLines): the base text comes back through git and the process
    // runner, the new text is read from disk. Every shape below must come out the same on both sides.
    public static TheoryData<string, string> Shapes => new()
    {
        { "1000 lines, trailing newline", Lines(1000) },
        { "1001 lines, trailing newline", Lines(1001) },
        { "1000 lines, no trailing newline", Lines(1000).TrimEnd('\n') },
        { "1001 lines, no trailing newline", Lines(1001).TrimEnd('\n') },
        { "1001 lines, CRLF", Lines(1001).Replace("\n", "\r\n") },
        { "1000 lines, CRLF, no trailing newline", Lines(1000).Replace("\n", "\r\n").TrimEnd('\r', '\n') },
        { "trailing blank lines", Lines(1000) + "\n\n" },
        { "empty", "" },
        { "one newline", "\n" },
    };

    [Theory]
    [MemberData(nameof(Shapes))]
    public async Task The_baseline_and_the_new_text_are_counted_the_same_way(string shape, string text)
    {
        var (h, wt) = await Team();
        using var _ = h;
        var expected = FileSizeModule.countLines(text);
        File.WriteAllText(Path.Combine(wt, Dir + "Shape.cs"), text);
        await h.Services.Git.CommitAllAsync(wt, "base", CancellationToken.None);
        await h.GitIn(h.Services.Git.IntegrationPath(TeamHarness.RunId), "merge", "--ff-only", GitWorkspace.TeamBranch(TeamHarness.RunId, "team-x"));

        var read = await h.Services.Git.BaseFileAsync(wt, TeamHarness.RunId, Dir + "Shape.cs", CancellationToken.None);
        Assert.Equal(expected, FileSizeModule.countLines(read!));

        // Same text on both sides, only the limit under it: a file that stays the same size is never a violation, and one more line is.
        var found = await FileSizeGate.EvaluateAsync(h.Services.Git, wt, TeamHarness.RunId, Math.Max(1, expected - 1), [], CancellationToken.None);
        Assert.Empty(found);
        File.AppendAllText(Path.Combine(wt, Dir + "Shape.cs"), text.EndsWith('\n') || text == "" ? "// more\n// more\n" : "\n// more\n// more");
        found = await FileSizeGate.EvaluateAsync(h.Services.Git, wt, TeamHarness.RunId, Math.Max(1, expected - 1), [], CancellationToken.None);
        var v = Assert.Single(found);
        Assert.Equal((expected, expected + 2), (v.File.Base!.Value, v.File.Lines));
    }

    [Fact]
    public async Task A_file_at_exactly_1000_at_base_may_not_become_1001_and_1000_stays_fine()
    {
        var (h, wt) = await Team();
        using var _ = h;
        Directory.CreateDirectory(Path.Combine(wt, Dir));
        File.WriteAllText(Path.Combine(wt, Dir + "Edge.cs"), Lines(1000).TrimEnd('\n')); // no trailing newline at base
        await h.Services.Git.CommitAllAsync(wt, "base", CancellationToken.None);
        await h.GitIn(h.Services.Git.IntegrationPath(TeamHarness.RunId), "merge", "--ff-only", GitWorkspace.TeamBranch(TeamHarness.RunId, "team-x"));

        File.WriteAllText(Path.Combine(wt, Dir + "Edge.cs"), Lines(1000)); // a trailing newline added: still 1000
        Assert.Empty(await FileSizeGate.EvaluateAsync(h.Services.Git, wt, TeamHarness.RunId, 1000, [], CancellationToken.None));

        File.WriteAllText(Path.Combine(wt, Dir + "Edge.cs"), Lines(1001).Replace("\n", "\r\n"));
        var v = Assert.Single(await FileSizeGate.EvaluateAsync(h.Services.Git, wt, TeamHarness.RunId, 1000, [], CancellationToken.None));
        Assert.Equal((FileSizeKind.Crossed, 1001, 1000), (v.Kind, v.File.Lines, v.File.Base!.Value));
    }

    [Fact]
    public async Task A_skipped_folder_name_is_no_way_round_the_limit_for_a_file_the_task_creates_or_moves()
    {
        var (h, wt) = await Team();
        using var _ = h;
        foreach (var d in new[] { "vendor", "tests/fixtures", "src/generated", "build", "web" })
            Directory.CreateDirectory(Path.Combine(wt, d));
        await BaseAsync(h, wt, (Dir + "Old.cs", 9), ("vendor/Theirs.cs", 9));

        Write(wt, "vendor/Big.cs", 20);                    // new, in a vendored folder
        Write(wt, "tests/fixtures/big.ts", 20);            // new, in a fixtures folder
        Write(wt, "src/generated/Big.cs", 20);             // new, in a folder called generated
        Write(wt, "build/Big.fs", 20);                     // new, in a build folder
        Write(wt, "web/api.d.ts", 20);                     // new declaration file
        Write(wt, "src/Model.g.cs", 20);                   // new file named like generated code
        File.Move(Path.Combine(wt, Dir + "Old.cs"), Path.Combine(wt, "vendor/Moved.cs")); // moved in
        Write(wt, "vendor/Moved.cs", 30);                  // and grown
        Write(wt, "vendor/Theirs.cs", 20);                 // already vendored at base: still exempt

        var paths = (await JudgeAsync(h, wt)).Select(v => v.File.Path).Order(StringComparer.Ordinal).ToList();

        Assert.Equal(
            ["build/Big.fs", "src/Model.g.cs", "src/generated/Big.cs", "tests/fixtures/big.ts", "vendor/Big.cs", "vendor/Moved.cs", "web/api.d.ts"], paths);
    }

    [Fact]
    public async Task The_plan_check_reads_the_files_at_or_near_the_limit_on_the_base_branch()
    {
        var (h, _) = await Team();
        using var _ = h;
        var repo = h.Services.Settings.Workspace.RepoPath;
        Directory.CreateDirectory(Path.Combine(repo, Dir));
        File.WriteAllText(Path.Combine(repo, Dir + "Near.cs"), Lines(9));
        File.WriteAllText(Path.Combine(repo, Dir + "Small.cs"), Lines(3));
        await h.GitIn(repo, "add", "-A");
        await h.GitIn(repo, "-c", "user.name=t", "-c", "user.email=t@t", "commit", "-qm", "files");

        var near = await FileSizeGate.NearLimitAsync([h.Services.Git], TeamHarness.RunId, h.Services.Settings.Workspace.BaseBranch, 10, CancellationToken.None);

        Assert.Equal(9, near[Dir + "Near.cs"]);
        Assert.False(near.ContainsKey(Dir + "Small.cs"));
    }

    [Fact]
    public void The_plan_check_refuses_an_exact_path_file_near_the_limit_with_no_room_for_a_sibling_before_any_model_call()
    {
        var examples = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "examples", "fares-v3");
        var handover = Core.ParseHandover(File.ReadAllText(Path.Combine(examples, "handover.json")));
        var plan = File.ReadAllText(Path.Combine(examples, "plan.json")).Replace("\"src/Bookings.Data/**\"", "\"src/Bookings.Data/Repo.cs\"");
        var near = new Dictionary<string, int> { ["src/Bookings.Data/Repo.cs"] = 990 };

        var refused = Core.ValidatePlan(handover, plan, [], null!, near, 1000);
        Assert.Contains(refused.Errors, e => e.Contains("src/Bookings.Data/Repo.cs") && e.Contains("folder or stem glob"));

        Assert.DoesNotContain(Core.ValidatePlan(handover, plan, [], null!, near, 0).Errors, e => e.Contains("folder or stem glob"));
        Assert.DoesNotContain(Core.ValidatePlan(handover, plan, [], null!, null!, 1000).Errors, e => e.Contains("folder or stem glob"));
    }

    [Fact]
    public void A_design_code_area_with_no_room_for_a_sibling_lets_the_plan_through_with_a_warning()
    {
        var examples = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "examples", "fares-v3");
        var handoverJson = File.ReadAllText(Path.Combine(examples, "handover.json")).Replace("\"src/Bookings.Data/**\"", "\"src/Bookings.Data/Repo.cs\", \"src/Bookings.Data/Logging/**\"");
        var handover = Core.ParseHandover(handoverJson);
        var plan = File.ReadAllText(Path.Combine(examples, "plan.json")).Replace("\"src/Bookings.Data/**\"", "\"src/Bookings.Data/Repo.cs\"");
        var near = new Dictionary<string, int> { ["src/Bookings.Data/Repo.cs"] = 990 };

        var result = Core.ValidatePlan(handover, plan, [], null!, near, 1000);

        Assert.True(result.IsValid, string.Join("; ", result.Errors));
        Assert.Contains(result.Warnings, w => w.Contains("src/Bookings.Data/Repo.cs") && w.Contains("code area"));
        Assert.Empty(Core.ValidatePlan(handover, plan, [], null!, null!, 1000).Warnings);
    }
}
