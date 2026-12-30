using System.Text.Json;
using Factory.Core;
using Factory.Harness;
using Factory.Harness.Registry;
using Factory.Integration.Tests.Support;
using Factory.S2;
using Xunit;
using FsCore = Factory.Core.Core;

namespace Factory.Integration.Tests.Cli;

/// `factory-s2 arch check`: the run's allow-list judge and ratchet on the working tree, against a frozen handover, with no run and no container.
[Collection(Support.ProcessEnvCollection.Name)] // one test puts a stand-in depcruise on the PATH
public class ArchCheckTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("arch-check").FullName;
    private string Repo => Path.Combine(_root, "repo");

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch (IOException) { }
        GC.SuppressFinalize(this);
    }

    private static ElementSpec El(string id, string area, string? repo = null) =>
        new(ElementId.NewElementId(id), id, FsCore.ToList([PathPatternModule.createOrFail(area)]), RiskLevel.Low, true,
            repo is null ? Microsoft.FSharp.Core.FSharpOption<string>.None : Microsoft.FSharp.Core.FSharpOption<string>.Some(repo), Microsoft.FSharp.Core.FSharpOption<string>.Some("Thin: the api owns the data"),
            Microsoft.FSharp.Collections.FSharpList<ElementGap>.Empty, Microsoft.FSharp.Core.FSharpOption<string>.None);

    private async Task<string> WriteHandoverAsync()
    {
        var b = await new DesigncHandoverReader().LoadAsync(Path.Combine(AppContext.BaseDirectory, "Fixtures", "handover"), S2Config.Default, CancellationToken.None);
        var h = b.WithElements(El("a", "src/A/**"), El("b", "src/B/**")).WithDependencies(("a", []), ("b", []));
        var path = Path.Combine(_root, "handover.json");
        await File.WriteAllTextAsync(path, FsCore.HandoverJson(h));
        return path;
    }

    private static string Proj(params string[] refs) =>
        "<Project Sdk=\"Microsoft.NET.Sdk\"><ItemGroup>" + string.Concat(refs.Select(r => $"<ProjectReference Include=\"{r}\" />")) + "</ItemGroup></Project>";

    private async Task SeedAsync(string aProject)
    {
        Directory.CreateDirectory(Path.Combine(Repo, "src", "A"));
        Directory.CreateDirectory(Path.Combine(Repo, "src", "B"));
        await File.WriteAllTextAsync(Path.Combine(Repo, "src", "A", "A.csproj"), aProject);
        await File.WriteAllTextAsync(Path.Combine(Repo, "src", "B", "B.csproj"), Proj());
        await File.WriteAllTextAsync(Path.Combine(Repo, ".gitignore"), ".factory/\n");
        foreach (var args in new[] { new[] { "init", "-q", "-b", "main" }, ["config", "user.name", "t"], ["config", "user.email", "t@localhost"], ["add", "-A"], ["commit", "-q", "-m", "base"] })
        {
            var r = await ProcessRunner.RunAsync("git", args, Repo, TimeSpan.FromSeconds(30));
            Assert.Equal(0, r.ExitCode);
        }
    }

    private static async Task<(int Code, string Out, string Err)> RunAsync(string repo, params string[] flags) => await RunWithAsync(RepoMap.Parse([repo]), flags);

    private static async Task<(int Code, string Out, string Err)> RunWithAsync(RepoMap repos, string[] flags, string? scratch = null)
    {
        var opts = new Dictionary<string, string>();
        for (var i = 0; i < flags.Length; i++)
            if (flags[i].StartsWith("--", StringComparison.Ordinal)) opts[flags[i][2..]] = i + 1 < flags.Length && !flags[i + 1].StartsWith("--", StringComparison.Ordinal) ? flags[++i] : "true";
        var (o, e) = (new StringWriter(), new StringWriter());
        var code = await ArchCheck.RunAsync(["check"], opts, repos, o, e, default, scratch);
        return (code, o.ToString(), e.ToString());
    }

    [Fact]
    public async Task A_clean_tree_exits_0()
    {
        await SeedAsync(Proj());
        var (code, output, _) = await RunAsync(Repo, "--handover", await WriteHandoverAsync());
        Assert.Equal(0, code);
        Assert.Contains("arch check: ok (0 debt)", output);
    }

    [Fact]
    public async Task A_pair_the_base_branch_already_crossed_is_debt_and_exits_0()
    {
        await SeedAsync(Proj("../B/B.csproj"));
        var (code, output, _) = await RunAsync(Repo, "--handover", await WriteHandoverAsync(), "--json");
        Assert.Equal(0, code);
        using var doc = JsonDocument.Parse(output);
        Assert.True(doc.RootElement.GetProperty("ok").GetBoolean());
        Assert.Empty(doc.RootElement.GetProperty("new").EnumerateArray());
        Assert.Equal("a", doc.RootElement.GetProperty("debt")[0].GetProperty("from").GetString());
        Assert.False(string.IsNullOrEmpty(doc.RootElement.GetProperty("handover").GetProperty("hash").GetString()));
    }

    [Fact]
    public async Task A_new_violation_exits_1_and_prints_the_edge_template()
    {
        await SeedAsync(Proj());
        await File.WriteAllTextAsync(Path.Combine(Repo, "src", "A", "A.csproj"), Proj("../B/B.csproj"));
        var handover = await WriteHandoverAsync();

        var (code, output, _) = await RunAsync(Repo, "--handover", handover);

        Assert.Equal(1, code);
        Assert.Contains("[EDGE a->b] src/A/A.csproj project reference to src/B/B.csproj", output);
        Assert.Contains("Why: a: Thin: the api owns the data. The design has no relationship a → b.", output);
        Assert.Contains("Fix: add the relationship in designc if it is intended (a new handover), or move the code.", output);
        Assert.Contains("Model: element a, element b; relationship a → b absent", output);

        var (_, json, _) = await RunAsync(Repo, "--handover", handover, "--json");
        using var doc = JsonDocument.Parse(json);
        Assert.False(doc.RootElement.GetProperty("ok").GetBoolean());
        Assert.Equal("b", doc.RootElement.GetProperty("new")[0].GetProperty("to").GetString());
    }

    [Fact]
    public async Task Since_a_ref_debt_in_a_file_changed_since_then_fails_and_debt_in_an_untouched_file_stays_excused()
    {
        await SeedAsync(Proj("../B/B.csproj"));
        var handover = await WriteHandoverAsync();

        var (plain, _, _) = await RunAsync(Repo, "--handover", handover);
        var (unchanged, _, _) = await RunAsync(Repo, "--handover", handover, "--since", "main");
        await File.WriteAllTextAsync(Path.Combine(Repo, "src", "B", "Other.cs"), "// not the project that carries the debt\n");
        var (otherFile, _, _) = await RunAsync(Repo, "--handover", handover, "--since", "main");
        await File.WriteAllTextAsync(Path.Combine(Repo, "src", "A", "New.cs"), "// a new source file next to the project that carries the debt\n");
        var (sameFolder, _, _) = await RunAsync(Repo, "--handover", handover, "--since", "main");
        Assert.Equal((0, 0, 0, 0), (plain, unchanged, otherFile, sameFolder)); // a project reference is touched only by its own .csproj

        await File.WriteAllTextAsync(Path.Combine(Repo, "src", "A", "A.csproj"), Proj("../B/B.csproj").Replace("<ItemGroup>", "<!-- changed --><ItemGroup>"));
        var (code, output, _) = await RunAsync(Repo, "--handover", handover, "--since", "main");

        Assert.Equal(1, code);
        Assert.Contains("Existing debt in a touched file: this task changed src/A/A.csproj", output);
        Assert.Contains("[EDGE a->b] src/A/A.csproj project reference to src/B/B.csproj", output);
        Assert.Contains("Fix: ", output);
        Assert.Contains("arch check: 0 new violations, 1 existing in touched files", output);
        var (plainAfter, _, _) = await RunAsync(Repo, "--handover", handover);
        Assert.Equal(0, plainAfter); // without --since the same tree is debt only

        var (_, json, _) = await RunAsync(Repo, "--handover", handover, "--since", "main", "--json");
        using var doc = JsonDocument.Parse(json);
        Assert.False(doc.RootElement.GetProperty("ok").GetBoolean());
        Assert.Equal("src/A/A.csproj", doc.RootElement.GetProperty("touchedDebt")[0].GetProperty("source").GetString());
    }

    [Fact]
    public async Task Since_needs_a_ref_that_resolves()
    {
        await SeedAsync(Proj());
        var (missing, _, err) = await RunAsync(Repo, "--handover", await WriteHandoverAsync(), "--since");
        Assert.Equal(2, missing);
        Assert.Contains("--since needs a value", err);

        var (bad, _, failed) = await RunAsync(Repo, "--handover", await WriteHandoverAsync(), "--since", "no-such-ref");
        Assert.Equal(2, bad);
        Assert.Contains("arch check failed", failed);
    }

    [Fact]
    public async Task A_baseline_file_turns_a_new_pair_into_debt()
    {
        await SeedAsync(Proj());
        await File.WriteAllTextAsync(Path.Combine(Repo, "src", "A", "A.csproj"), Proj("../B/B.csproj"));
        var baseline = Path.Combine(_root, "baseline.json");
        await File.WriteAllTextAsync(baseline, """{"debt":[{"from":"a","to":"b"}]}""");

        var (code, output, _) = await RunAsync(Repo, "--handover", await WriteHandoverAsync(), "--baseline", baseline);

        Assert.Equal(0, code);
        Assert.Contains("debt: a -> b", output);
    }

    private async Task<string> WriteInvariantHandoverAsync(params (string Id, string Severity, string[] Scope)[] invariants)
    {
        var b = await new DesigncHandoverReader().LoadAsync(Path.Combine(AppContext.BaseDirectory, "Fixtures", "handover"), S2Config.Default, CancellationToken.None);
        var h = b.WithElements(El("a", "src/A/**"), El("b", "src/B/**")).WithDependencies(("a", []), ("b", [])).WithInvariants(invariants);
        var path = Path.Combine(_root, "handover.json");
        await File.WriteAllTextAsync(path, FsCore.HandoverJson(h));
        return path;
    }

    private async Task CommitAsync(string message)
    {
        foreach (var args in new[] { new[] { "add", "-A" }, ["commit", "-q", "-m", message] })
            Assert.Equal(0, (await ProcessRunner.RunAsync("git", args, Repo, TimeSpan.FromSeconds(30))).ExitCode);
    }

    private const string Built = "class Ship { void Run(string id) { _log.Info(\"Shipped \" + id); } }\n";
    private const string Structured = "class Ship { void Run(string id) { _log.Info(\"Shipped {OrderId}\", id); } }\n";

    [Fact]
    public async Task A_new_hard_invariant_finding_exits_1_and_prints_the_invariant_template()
    {
        await SeedAsync(Proj());
        await File.WriteAllTextAsync(Path.Combine(Repo, "src", "A", "Ship.cs"), Built);
        var handover = await WriteInvariantHandoverAsync(("INV-9", "hard", ["a"]));

        var (code, output, _) = await RunAsync(Repo, "--handover", handover);

        Assert.Equal(1, code);
        Assert.Contains("[INV INV-9] src/A/Ship.cs:1 (hard) class Ship", output);
        Assert.Contains("Why: Log lines built from strings cannot be searched by field (INV-9).", output);
        Assert.Contains("Fix: Pass a constant message and the values as fields.", output);
        Assert.Contains("Model: invariants.json INV-9; rule structured-logging; scope elements a", output);
        Assert.Contains("arch check: 1 new violation, 0 debt", output);

        var (_, json, _) = await RunAsync(Repo, "--handover", handover, "--json");
        using var doc = JsonDocument.Parse(json);
        Assert.False(doc.RootElement.GetProperty("ok").GetBoolean());
        var found = doc.RootElement.GetProperty("invariants").GetProperty("new")[0];
        Assert.Equal("INV-9", found.GetProperty("invariant").GetString());
        Assert.Equal("hard", found.GetProperty("severity").GetString());
        Assert.Equal("src/A/Ship.cs", found.GetProperty("file").GetString());
        Assert.Equal(1, found.GetProperty("line").GetInt32());
    }

    [Fact]
    public async Task A_finding_the_base_branch_already_had_is_debt_and_exits_0()
    {
        await SeedAsync(Proj());
        await File.WriteAllTextAsync(Path.Combine(Repo, "src", "A", "Ship.cs"), Built);
        await CommitAsync("debt");
        var handover = await WriteInvariantHandoverAsync(("INV-9", "hard", []));

        var (code, output, _) = await RunAsync(Repo, "--handover", handover);
        Assert.Equal(0, code);
        Assert.Contains("debt: INV INV-9 src/A/Ship.cs:1 (already on the baseline)", output);
        Assert.Contains("arch check: ok (1 debt)", output);

        // a second string-built call is the task's, whatever the first one was
        await File.WriteAllTextAsync(Path.Combine(Repo, "src", "A", "Ship.cs"), Built + Built.Replace("Ship", "Ship2"));
        Assert.Equal(1, (await RunAsync(Repo, "--handover", handover)).Code);

        // fixing it leaves nothing
        await File.WriteAllTextAsync(Path.Combine(Repo, "src", "A", "Ship.cs"), Structured);
        var (fixedCode, fixedOut, _) = await RunAsync(Repo, "--handover", handover);
        Assert.Equal(0, fixedCode);
        Assert.Contains("arch check: ok (0 debt)", fixedOut);
    }

    [Theory]
    [InlineData("hard", true, 1)]
    [InlineData("hard", false, 0)]
    [InlineData("soft", true, 0)]
    public async Task Since_a_hard_invariant_debt_blocks_only_in_a_file_changed_since_then(string severity, bool touch, int expected)
    {
        await SeedAsync(Proj());
        await File.WriteAllTextAsync(Path.Combine(Repo, "src", "A", "Ship.cs"), Built);
        await CommitAsync("debt");
        var handover = await WriteInvariantHandoverAsync(("INV-9", severity, []));
        var other = touch ? "Ship.cs" : "Other.cs";
        await File.WriteAllTextAsync(Path.Combine(Repo, "src", "A", other), touch ? Built + "// touched\n" : "// unrelated\n");

        var (code, output, _) = await RunAsync(Repo, "--handover", handover, "--since", "main");

        Assert.Equal(expected, code);
        if (expected == 1)
        {
            Assert.Contains("Existing debt in a touched file: this task changed src/A/Ship.cs", output);
            Assert.Contains("[INV INV-9] src/A/Ship.cs:1", output);
            var (_, json, _) = await RunAsync(Repo, "--handover", handover, "--since", "main", "--json");
            using var doc = JsonDocument.Parse(json);
            Assert.False(doc.RootElement.GetProperty("ok").GetBoolean());
            Assert.Equal("src/A/Ship.cs", doc.RootElement.GetProperty("invariants").GetProperty("touchedDebt")[0].GetProperty("file").GetString());
        }
    }

    [Fact]
    public async Task A_soft_invariant_is_advisory_and_exits_0()
    {
        await SeedAsync(Proj());
        await File.WriteAllTextAsync(Path.Combine(Repo, "src", "A", "Ship.cs"), Built);
        var (code, output, _) = await RunAsync(Repo, "--handover", await WriteInvariantHandoverAsync(("INV-5", "soft", [])));

        Assert.Equal(0, code);
        Assert.Contains("[INV INV-5] src/A/Ship.cs:1 (soft)", output);
        Assert.Contains("arch check: ok (0 debt, 1 advisory)", output);
    }

    [Fact]
    public async Task An_invariant_scoped_to_another_element_does_not_judge_this_code()
    {
        await SeedAsync(Proj());
        await File.WriteAllTextAsync(Path.Combine(Repo, "src", "A", "Ship.cs"), Built);
        var (code, output, _) = await RunAsync(Repo, "--handover", await WriteInvariantHandoverAsync(("INV-9", "hard", ["b"])));
        Assert.Equal(0, code);
        Assert.DoesNotContain("INV-9", output);
    }

    [Fact]
    public async Task A_baseline_file_lists_invariant_debt_and_a_handover_without_invariants_prints_nothing_new()
    {
        await SeedAsync(Proj());
        await File.WriteAllTextAsync(Path.Combine(Repo, "src", "A", "Ship.cs"), Built);
        var handover = await WriteInvariantHandoverAsync(("INV-9", "hard", []));
        var (_, first, _) = await RunAsync(Repo, "--handover", handover, "--json");
        var baseline = Path.Combine(_root, "baseline.json");
        // a saved --json output is a baseline: its new findings are not debt yet, so build the debt entry by hand
        await File.WriteAllTextAsync(baseline, """{"debt":[],"invariants":{"debt":[{"invariant":"INV-9","file":"src/A/Ship.cs","text":"class Ship { void Run(string id) { _log.Info(\"Shipped \" + id); } }"}]}}""");

        Assert.Contains("INV-9", first);
        var (code, output, _) = await RunAsync(Repo, "--handover", handover, "--baseline", baseline);
        Assert.Equal(0, code);
        Assert.Contains("debt: INV INV-9", output);
    }

    [Fact]
    public async Task Invariant_findings_are_judged_per_repo_and_the_saved_debt_names_the_repo()
    {
        // two repos, each with the same file path and the same line: one finding must not hide the other's
        await SeedAsync(Proj());
        var other = Path.Combine(_root, "other");
        Directory.CreateDirectory(Path.Combine(other, "src", "A"));
        await File.WriteAllTextAsync(Path.Combine(other, "src", "A", "A.csproj"), Proj());
        foreach (var args in new[] { new[] { "init", "-q", "-b", "main" }, ["config", "user.name", "t"], ["config", "user.email", "t@localhost"], ["add", "-A"], ["commit", "-q", "-m", "base"] })
            Assert.Equal(0, (await ProcessRunner.RunAsync("git", args, other, TimeSpan.FromSeconds(30))).ExitCode);
        // Api already has the finding on its base; Web adds the identical one now
        await File.WriteAllTextAsync(Path.Combine(Repo, "src", "A", "Ship.cs"), Built);
        await CommitAsync("debt in Api");
        await File.WriteAllTextAsync(Path.Combine(other, "src", "A", "Ship.cs"), Built);

        var b = await new DesigncHandoverReader().LoadAsync(Path.Combine(AppContext.BaseDirectory, "Fixtures", "handover"), S2Config.Default, CancellationToken.None);
        var h = b.WithElements(El("a", "src/A/**", "Api"), El("b", "src/B/**", "Web")).WithDependencies(("a", []), ("b", [])).WithInvariants(("INV-9", "hard", []));
        var handover = Path.Combine(_root, "h-two.json");
        await File.WriteAllTextAsync(handover, FsCore.HandoverJson(h));
        var repos = RepoMap.Parse([$"Api={Repo}", $"Web={other}"]);

        var (code, json, _) = await RunWithAsync(repos, ["--handover", handover, "--json"]);
        Assert.Equal(1, code);
        using var doc = JsonDocument.Parse(json);
        var inv = doc.RootElement.GetProperty("invariants");
        Assert.Equal("Web", Assert.Single(inv.GetProperty("new").EnumerateArray()).GetProperty("repo").GetString());
        Assert.Equal("Api", Assert.Single(inv.GetProperty("debt").EnumerateArray()).GetProperty("repo").GetString());

        var (_, text, _) = await RunWithAsync(repos, ["--handover", handover]);
        Assert.Contains("(repo Web) [INV INV-9] src/A/Ship.cs:1", text);
        Assert.Contains("debt: INV INV-9 [Api] src/A/Ship.cs:1", text);

        // the saved output is a baseline: Api's debt is debt there, and Web's finding is still new
        var baseline = Path.Combine(_root, "two-baseline.json");
        await File.WriteAllTextAsync(baseline, json);
        Assert.Equal(1, (await RunWithAsync(repos, ["--handover", handover, "--baseline", baseline])).Code);
        // with Web's finding saved as debt too, it round-trips to a pass
        var debtJson = JsonDocument.Parse(json).RootElement.GetProperty("invariants").GetProperty("new")[0].GetRawText();
        await File.WriteAllTextAsync(baseline, "{\"debt\":[],\"invariants\":{\"debt\":[" + inv.GetProperty("debt")[0].GetRawText() + "," + debtJson + "]}}");
        Assert.Equal(0, (await RunWithAsync(repos, ["--handover", handover, "--baseline", baseline])).Code);
    }

    [Fact]
    public async Task A_missing_handover_exits_2()
    {
        await SeedAsync(Proj());
        var (code, _, err) = await RunAsync(Repo, "--handover", Path.Combine(_root, "nope"));
        Assert.Equal(2, code);
        Assert.Contains("handover not found", err);

        var (none, _, hint) = await RunAsync(Repo, "--registry", Path.Combine(_root, "no-registry"));
        Assert.Equal(2, none);
        Assert.Contains("no frozen handover found", hint);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("42")]
    [InlineData("""{"debt":5}""")]
    [InlineData("""{"other":[]}""")]
    [InlineData("""[{"from":"a"}]""")]
    [InlineData("""[{"from":"a","to":null}]""")]
    [InlineData("""[{"from":"","to":"b"}]""")]
    [InlineData("""[1]""")]
    public async Task A_malformed_baseline_exits_2_and_is_not_treated_as_empty(string content)
    {
        await SeedAsync(Proj());
        await File.WriteAllTextAsync(Path.Combine(Repo, "src", "A", "A.csproj"), Proj("../B/B.csproj"));
        var baseline = Path.Combine(_root, "baseline.json");
        await File.WriteAllTextAsync(baseline, content);

        var (code, _, err) = await RunAsync(Repo, "--handover", await WriteHandoverAsync(), "--baseline", baseline);

        Assert.Equal(2, code);
        Assert.Contains("is not readable", err);
    }

    [Fact]
    public async Task A_bare_array_baseline_and_an_empty_one_are_read()
    {
        await SeedAsync(Proj());
        await File.WriteAllTextAsync(Path.Combine(Repo, "src", "A", "A.csproj"), Proj("../B/B.csproj"));
        var handover = await WriteHandoverAsync();
        var baseline = Path.Combine(_root, "baseline.json");

        await File.WriteAllTextAsync(baseline, """[{"from":"a","to":"b"}]""");
        Assert.Equal(0, (await RunAsync(Repo, "--handover", handover, "--baseline", baseline)).Code);

        await File.WriteAllTextAsync(baseline, "[]");
        Assert.Equal(1, (await RunAsync(Repo, "--handover", handover, "--baseline", baseline)).Code);

        Assert.Equal(2, (await RunAsync(Repo, "--handover", handover, "--baseline", Path.Combine(_root, "missing.json"))).Code);
    }

    [Theory]
    [InlineData("--handover")]
    [InlineData("--baseline")]
    [InlineData("--base")]
    public async Task A_value_flag_without_its_value_exits_2(string flag)
    {
        await SeedAsync(Proj());
        var (code, _, err) = await RunAsync(Repo, flag);
        Assert.Equal(2, code);
        Assert.Contains($"{flag} needs a value", err);
    }

    [Fact]
    public async Task The_check_is_read_only_and_leaves_no_worktree_behind()
    {
        await SeedAsync(Proj());
        await File.WriteAllTextAsync(Path.Combine(Repo, "src", "A", "A.csproj"), Proj("../B/B.csproj"));

        // a handover directory (not a json file): `run` would freeze it into <repo>/.factory/handovers/
        var dir = Path.Combine(AppContext.BaseDirectory, "Fixtures", "handover");
        var (code, _, _) = await RunAsync(Repo, "--handover", dir);

        Assert.Equal(0, code);
        Assert.False(Directory.Exists(Path.Combine(Repo, ".factory")), "nothing is written under the repo");
        var worktrees = await ProcessRunner.RunAsync("git", ["worktree", "list", "--porcelain"], Repo, TimeSpan.FromSeconds(30));
        Assert.Equal(1, worktrees.Output.Split('\n').Count(l => l.StartsWith("worktree ", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task The_baseline_scratch_folder_is_removed_when_the_check_ends()
    {
        await SeedAsync(Proj());
        var scratch = Path.Combine(_root, "scratch"); // this test's own scratch root: nothing else writes here
        var (code, _, _) = await RunWithAsync(RepoMap.Parse([Repo]), ["--handover", await WriteHandoverAsync()], scratch);

        Assert.Equal(0, code);
        Assert.True(Directory.Exists(scratch));
        Assert.Empty(Directory.GetFileSystemEntries(scratch));
    }

    [Fact]
    public async Task A_base_branch_that_exists_only_as_origin_is_still_used()
    {
        await SeedAsync(Proj("../B/B.csproj"));
        foreach (var args in new[] { new[] { "update-ref", "refs/remotes/origin/main", "HEAD" }, ["branch", "-m", "work"] })
            Assert.Equal(0, (await ProcessRunner.RunAsync("git", args, Repo, TimeSpan.FromSeconds(30))).ExitCode);

        var (code, output, _) = await RunAsync(Repo, "--handover", await WriteHandoverAsync());

        Assert.Equal(0, code);
        Assert.Contains("debt: a -> b", output);
    }

    [Fact]
    public void Newest_is_the_latest_created_and_a_tie_goes_to_the_later_name()
    {
        string Freeze(string name, string created)
        {
            var dir = Path.Combine(_root, "reg", "handovers", name);
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "handover.yaml"), $"id: {name}\nwork_item: W-1\ncreated: {created}\n");
            return dir;
        }
        Freeze("20261001-aaaa", "2026-10-01T10:00:00Z");
        var newest = Freeze("20261002-bbbb", "2026-10-02T10:00:00Z");
        Freeze("20260930-cccc", "2026-09-30T10:00:00Z");
        Directory.CreateDirectory(Path.Combine(_root, "reg", "handovers", "not-a-handover"));
        Assert.Equal(newest, StaleHandover.Newest(Path.Combine(_root, "reg")));

        var tie = Freeze("20261002-dddd", "2026-10-02T10:00:00Z");
        Assert.Equal(tie, StaleHandover.Newest(Path.Combine(_root, "reg")));
        Assert.Null(StaleHandover.Newest(Path.Combine(_root, "empty")));
    }

    private async Task<string> SeedTsAsync()
    {
        await SeedAsync(Proj());
        await File.WriteAllTextAsync(Path.Combine(Repo, "src", "A", "x.ts"), "export const x = 1;\n");
        return await WriteHandoverAsync();
    }

    /// Runs `body` with a stand-in `depcruise` (a sh script) first on the PATH. Unix only: callers return early on Windows.
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    private async Task WithFakeDepcruiseAsync(string script, Func<Task> body)
    {
        var bin = Directory.CreateDirectory(Path.Combine(_root, "bin")).FullName;
        var fake = Path.Combine(bin, "depcruise");
        await File.WriteAllTextAsync(fake, "#!/bin/sh\n" + script + "\n");
        File.SetUnixFileMode(fake, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var path = Environment.GetEnvironmentVariable("PATH");
        Environment.SetEnvironmentVariable("PATH", bin + Path.PathSeparator + path);
        try { await body(); }
        finally { Environment.SetEnvironmentVariable("PATH", path); }
    }

    [Fact]
    public async Task A_depcruise_that_gives_no_report_exits_2_not_a_pass()
    {
        if (OperatingSystem.IsWindows()) return;
        var handover = await SeedTsAsync();
        await WithFakeDepcruiseAsync("echo boom\nexit 3", async () =>
        {
            var (code, _, err) = await RunAsync(Repo, "--handover", handover);
            Assert.Equal(2, code);
            Assert.Contains("depcruise", err);
        });
    }

    [Fact]
    public async Task A_depcruise_that_exits_nonzero_exits_2_even_with_a_parseable_report()
    {
        if (OperatingSystem.IsWindows()) return;
        var handover = await SeedTsAsync();
        await WithFakeDepcruiseAsync("echo '{\"modules\":[]}'\nexit 3", async () =>
        {
            var (code, _, err) = await RunAsync(Repo, "--handover", handover);
            Assert.Equal(2, code);
            Assert.Contains("depcruise exited 3", err);
        });
    }

    [Fact]
    public async Task A_baseline_with_no_ts_files_is_not_scanned_for_imports()
    {
        if (OperatingSystem.IsWindows()) return;
        await SeedAsync(Proj()); // the committed base has no TS/JS
        await File.WriteAllTextAsync(Path.Combine(Repo, "src", "A", "x.ts"), "export const x = 1;\n"); // the working tree does
        var handover = await WriteHandoverAsync();
        // reports only where a .ts file exists: a scan of the baseline checkout would fail
        await WithFakeDepcruiseAsync("""if [ -f src/A/x.ts ]; then echo '{"modules":[]}'; else echo boom; exit 1; fi""", async () =>
        {
            var (code, _, err) = await RunAsync(Repo, "--handover", handover);
            Assert.Equal(0, code);
            Assert.Equal("", err);
        });
    }

    [Fact]
    public async Task TS_files_only_in_folders_the_scan_excludes_do_not_start_depcruise()
    {
        if (OperatingSystem.IsWindows()) return;
        await SeedAsync(Proj());
        foreach (var dir in new[] { ".factory", "dist" })
        {
            Directory.CreateDirectory(Path.Combine(Repo, dir));
            await File.WriteAllTextAsync(Path.Combine(Repo, dir, "x.ts"), "export const x = 1;\n");
        }
        var handover = await WriteHandoverAsync();
        await WithFakeDepcruiseAsync("echo boom\nexit 1", async () =>
        {
            var (code, _, err) = await RunAsync(Repo, "--handover", handover);
            Assert.Equal(0, code);
            Assert.Equal("", err);
        });
    }

    [Fact]
    public async Task A_repo_alias_that_matches_no_element_exits_2_and_lists_the_known_aliases()
    {
        await SeedAsync(Proj());
        var b = await new DesigncHandoverReader().LoadAsync(Path.Combine(AppContext.BaseDirectory, "Fixtures", "handover"), S2Config.Default, CancellationToken.None);
        var withRepo = b.WithElements(El("a", "src/A/**", "Api"), El("b", "src/B/**")).WithDependencies(("a", []), ("b", []));
        var handover = Path.Combine(_root, "h2.json");
        await File.WriteAllTextAsync(handover, FsCore.HandoverJson(withRepo));

        var (code, _, err) = await RunWithAsync(RepoMap.Parse([$"Typo={Repo}"]), ["--handover", handover]);

        Assert.Equal(2, code);
        Assert.Contains("repo alias 'Typo' matches no element", err);
        Assert.Contains("known aliases: Api", err);
        Assert.Equal(0, (await RunWithAsync(RepoMap.Parse([$"Api={Repo}"]), ["--handover", handover])).Code);
    }

    [Theory]
    [InlineData("run", "--repo")]
    [InlineData("arch", "check", "--repo")]
    [InlineData("arch", "check", "--repo", "--json")]
    public void A_repo_flag_without_a_value_is_an_error(params string[] args)
    {
        var map = RepoMap.FromArgs(args);
        Assert.Contains(map.Errors, e => e.Contains("--repo needs a value"));
    }

    [Fact]
    public async Task An_explicit_base_that_does_not_resolve_exits_2_but_the_default_base_missing_is_only_a_note()
    {
        await SeedAsync(Proj("../B/B.csproj"));
        var handover = await WriteHandoverAsync();

        var (code, _, err) = await RunAsync(Repo, "--handover", handover, "--base", "nope");
        Assert.Equal(2, code);
        Assert.Contains("--base 'nope' does not resolve", err);

        // the default base is main: rename it away and the check still runs, with no baseline
        Assert.Equal(0, (await ProcessRunner.RunAsync("git", ["branch", "-m", "work"], Repo, TimeSpan.FromSeconds(30))).ExitCode);
        var (code2, output, _) = await RunAsync(Repo, "--handover", handover);
        Assert.Equal(1, code2);
        Assert.Contains("nothing is treated as debt", output);
    }

    [Fact]
    public async Task A_git_failure_while_resolving_the_base_exits_2()
    {
        await SeedAsync(Proj());
        var handover = await WriteHandoverAsync();
        Directory.Delete(Path.Combine(Repo, ".git"), true); // not a repo any more: rev-parse fails with 128, which is not "no such ref"

        var (code, _, err) = await RunAsync(Repo, "--handover", handover);

        Assert.Equal(2, code);
        Assert.Contains("arch check failed", err);
    }

    [Fact]
    public async Task A_malformed_project_file_exits_2_and_names_it()
    {
        await SeedAsync(Proj());
        await File.WriteAllTextAsync(Path.Combine(Repo, "src", "B", "B.csproj"), "<Project><oops");

        var (code, _, err) = await RunAsync(Repo, "--handover", await WriteHandoverAsync());

        Assert.Equal(2, code);
        Assert.Contains(Path.Combine("src", "B", "B.csproj"), err);
    }

    [Fact]
    public async Task Skipped_folders_are_not_entered_even_when_unreadable()
    {
        if (OperatingSystem.IsWindows()) return;
        await SeedAsync(Proj());
        var handover = await WriteHandoverAsync();
        var locked = Directory.CreateDirectory(Path.Combine(Repo, "node_modules", "locked")).FullName;
        await File.WriteAllTextAsync(Path.Combine(Repo, "node_modules", "locked", "P.csproj"), "<Project><oops");
        File.SetUnixFileMode(locked, UnixFileMode.None);
        try
        {
            var (code, _, _) = await RunAsync(Repo, "--handover", handover);
            Assert.Equal(0, code);
        }
        finally { File.SetUnixFileMode(locked, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute); }
    }
}
