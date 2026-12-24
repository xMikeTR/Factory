using Factory.Core;
using Microsoft.FSharp.Collections;
using Factory.Harness;
using Factory.Harness.Registry;
using Factory.S2;
using Factory.S2.Git;
using Xunit;

namespace Factory.Integration.Tests.Verify;

using Core = Factory.Core.Core;

/// The handover's frozen acceptance specs: copied hash-checked beside the frozen JSON, seeded once into the repo by the Factory, and judged
/// (before any model call) for whether the runner and the packages they import exist.
public sealed class AcceptanceSeedTests : IDisposable
{
    private const string SpecPath = "tests/acceptance/bookings-ui/AC-1.spec.ts";
    private const string FixturePath = "tests/acceptance/fixture.ts";
    private const string SpecText = "import { test, expect } from \"./../fixture\";\ntest(\"x\", async ({ page }) => { expect(1).toBe(1); });\n";
    private const string FixtureText = "import { test as base } from \"@playwright/test\";\nimport AxeBuilder from \"@axe-core/playwright\";\nexport const test = base;\nexport { expect } from \"@playwright/test\";\nvoid AxeBuilder;\n";
    private readonly string _state = Directory.CreateTempSubdirectory("accept-seed-state").FullName;

    public void Dispose() { try { Directory.Delete(_state, true); } catch (IOException) { } }

    private async Task<string> HandoverDirAsync(string specText = SpecText)
    {
        var dir = Path.Combine(_state, "handover-src", "20261013-ui");
        Directory.CreateDirectory(Path.Combine(dir, "tests", "acceptance", "bookings-ui"));
        var elements = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "Fixtures", "designc", "handover-elements-2.json"));
        await File.WriteAllTextAsync(Path.Combine(dir, "elements.json"), elements);
        await File.WriteAllTextAsync(Path.Combine(dir, SpecPath), specText);
        await File.WriteAllTextAsync(Path.Combine(dir, FixturePath), FixtureText);
        await File.WriteAllTextAsync(Path.Combine(dir, "handover.yaml"),
            $"id: 20261013-ui\nelements: \"elements.json\"\nspecs: [\"{SpecPath}\", \"{FixturePath}\"]\nfiles:\n" +
            $"  - {{ path: \"elements.json\", hash: {DesigncHandoverReader.Hash16(elements)} }}\n" +
            $"  - {{ path: \"{SpecPath}\", hash: {DesigncHandoverReader.Hash16(specText)} }}\n" +
            $"  - {{ path: \"{FixturePath}\", hash: {DesigncHandoverReader.Hash16(FixtureText)} }}\n");
        return dir;
    }

    private sealed record Frozen(string Json, Handover Handover, string RunDir);

    private async Task<Frozen> FreezeAsync(string specText = SpecText, string runId = "r1")
    {
        var json = await HandoverInput.ResolveAsync(await HandoverDirAsync(specText), _state, default);
        var handover = Core.ParseHandover(await File.ReadAllTextAsync(json));
        var runDir = Path.Combine(_state, "runs", runId);
        HandoverInput.CopyAcceptanceSpecsToRun(handover, json, runDir);
        return new(json, handover, runDir);
    }

    [Fact]
    public async Task Freezing_copies_each_spec_and_its_fixture_beside_the_json_and_into_the_run()
    {
        var f = await FreezeAsync();
        Assert.Equal(SpecText, File.ReadAllText(Path.Combine(HandoverInput.SpecsFolder(f.Json), SpecPath)));
        Assert.Equal(FixtureText, File.ReadAllText(Path.Combine(HandoverInput.RunSpecsFolder(f.RunDir), FixturePath)));
    }

    [Fact]
    public async Task A_spec_that_no_longer_matches_its_hash_refuses_the_freeze()
    {
        var dir = await HandoverDirAsync();
        await File.WriteAllTextAsync(Path.Combine(dir, SpecPath), SpecText + "// edited\n");
        var e = await Assert.ThrowsAsync<FactoryRejectedException>(() => HandoverInput.ResolveAsync(dir, _state, default));
        Assert.Contains("malformed", e.Message);
        Assert.Contains(SpecPath, string.Join('\n', e.Errors));
    }

    [Fact]
    public async Task A_frozen_json_without_its_specs_folder_is_refused_when_a_run_starts()
    {
        var f = await FreezeAsync();
        Directory.Delete(HandoverInput.SpecsFolder(f.Json), true);
        var e = Assert.Throws<FactoryRejectedException>(() => HandoverInput.CopyAcceptanceSpecsToRun(f.Handover, f.Json, Path.Combine(_state, "runs", "r2")));
        Assert.Contains("not beside it", e.Message);
    }

    private async Task<(GitWorkspace Git, string Integration, UiPreviewFixture Fx)> RepoAsync()
    {
        var fx = await UiPreviewFixture.CreateAsync();
        var git = new GitWorkspace(fx.Repo, Path.Combine(_state, "ws"));
        return (git, await git.EnsureIntegrationAsync("r1", "main", default), fx);
    }

    [Fact]
    public async Task Seeding_writes_the_frozen_files_commits_them_and_a_second_seed_is_a_no_op()
    {
        var f = await FreezeAsync();
        var (git, integration, _) = await RepoAsync();
        await AcceptanceSeed.SeedAsync(git, "r1", integration, f.Handover, f.RunDir, default);
        Assert.Equal(SpecText, File.ReadAllText(Path.Combine(integration, SpecPath)));
        Assert.Equal(FixtureText, File.ReadAllText(Path.Combine(integration, FixturePath)));
        Assert.Equal(4, AcceptanceSeed.UnchangedSeeded(integration, f.Handover).Count);   // both files and the two seed records beside them
        Assert.Equal(AcceptanceSeed.RecordText(SpecPath, DesigncHandoverReader.Hash16(SpecText)), File.ReadAllText(Path.Combine(integration, AcceptanceSeed.RecordPath(SpecPath))));
        var head = (await ProcessRunner.RunAsync("git", ["rev-parse", "HEAD"], integration, TimeSpan.FromSeconds(30))).Output;
        await AcceptanceSeed.SeedAsync(git, "r1", integration, f.Handover, f.RunDir, default);
        Assert.Equal(head, (await ProcessRunner.RunAsync("git", ["rev-parse", "HEAD"], integration, TimeSpan.FromSeconds(30))).Output);
    }

    [Fact]
    public async Task A_repo_already_holding_a_different_copy_is_refused_and_nothing_is_overwritten()
    {
        var f = await FreezeAsync();
        var (git, integration, _) = await RepoAsync();
        var existing = Path.Combine(integration, SpecPath);
        Directory.CreateDirectory(Path.GetDirectoryName(existing)!);
        await File.WriteAllTextAsync(existing, "// someone else's\n");
        var e = await Assert.ThrowsAsync<FactoryRejectedException>(() => AcceptanceSeed.SeedAsync(git, "r1", integration, f.Handover, f.RunDir, default));
        Assert.Contains("differ from the frozen ones", e.Message);
        Assert.Contains(SpecPath, string.Join('\n', e.Errors));
        Assert.Equal("// someone else's\n", File.ReadAllText(existing));
        Assert.DoesNotContain(SpecPath, AcceptanceSeed.UnchangedSeeded(integration, f.Handover));
    }

    [Fact]
    public async Task The_preflight_names_what_is_missing_and_the_install_command_then_passes_once_the_repo_declares_it()
    {
        var f = await FreezeAsync();
        var (_, _, fx) = await RepoAsync();
        var specs = HandoverInput.SpecsFolder(f.Json);
        var refusal = await RunnableChecksPreflight.RefusalAsync(fx.Repo, "main", "npx playwright test --reporter=json", specs, f.Handover, default);
        Assert.NotNull(refusal);
        Assert.Contains("@axe-core/playwright", refusal);
        Assert.Contains("npm", refusal);

        await File.WriteAllTextAsync(Path.Combine(fx.Repo, "package.json"),
            "{\"devDependencies\":{\"@playwright/test\":\"1.0.0\",\"@axe-core/playwright\":\"4.0.0\"}}");
        await File.WriteAllTextAsync(Path.Combine(fx.Repo, "playwright.config.ts"), "export default {};\n");
        await UiPreviewFixture.Git(fx.Repo, "add", "-A");
        await UiPreviewFixture.Git(fx.Repo, "commit", "-qm", "tooling");
        Assert.Null(await RunnableChecksPreflight.RefusalAsync(fx.Repo, "main", "npx playwright test --reporter=json", specs, f.Handover, default));
    }

    // --- a run after an earlier run of the Factory seeded the same files ---

    private const string SpecV2 = "import { test, expect } from \"./../fixture\";\ntest(\"x\", async ({ page }) => { expect(2).toBe(2); });\n";
    private const string Subject = "factory: seed acceptance specs for r1";

    /// Run r1 seeds the specs and its branch is merged to main (a fast-forward, as a PR merged without squashing would leave main).
    private async Task<UiPreviewFixture> EarlierRunMergedAsync()
    {
        var f = await FreezeAsync();
        var (git, integration, fx) = await RepoAsync();
        await AcceptanceSeed.SeedAsync(git, "r1", integration, f.Handover, f.RunDir, default);
        await UiPreviewFixture.Git(fx.Repo, "merge", "--ff-only", "factory/r1/integration");
        return fx;
    }

    private async Task<(IReadOnlyList<string> Replaced, string Integration, GitWorkspace Git)> SecondRunAsync(string repo, string? specText = null, string stateName = "ws2", string runId = "r2")
    {
        var f = await FreezeAsync(specText ?? SpecV2, runId);
        var git = new GitWorkspace(repo, Path.Combine(_state, stateName));
        var integration = await git.EnsureIntegrationAsync(runId, "main", default);
        return (await AcceptanceSeed.SeedAsync(git, runId, integration, f.Handover, f.RunDir, default), integration, git);
    }

    private static async Task<string> GitOut(string dir, params string[] args)
    {
        var r = await ProcessRunner.RunAsync("git", args, dir, TimeSpan.FromSeconds(30));
        Assert.True(r.Succeeded, "git " + string.Join(' ', args) + "\n" + r.Tail());
        return r.Output.Trim();
    }

    [Fact]
    public async Task A_newer_version_replaces_the_copy_an_earlier_Factory_run_seeded_and_says_so()
    {
        var fx = await EarlierRunMergedAsync();
        var (replaced, integration, _) = await SecondRunAsync(fx.Repo);

        Assert.Equal([SpecPath], replaced);                       // the fixture is unchanged, so only the spec was replaced
        Assert.Equal(SpecV2, File.ReadAllText(Path.Combine(integration, SpecPath)));
        Assert.Equal(FixtureText, File.ReadAllText(Path.Combine(integration, FixturePath)));
        Assert.Equal("factory: seed acceptance specs for r2", await GitOut(integration, "log", "-1", "--format=%s"));
        Assert.Equal("", await GitOut(integration, "status", "--porcelain"));
    }

    [Fact]
    public async Task A_copy_a_person_edited_after_the_Factory_seeded_it_is_still_refused()
    {
        var fx = await EarlierRunMergedAsync();
        await File.WriteAllTextAsync(Path.Combine(fx.Repo, SpecPath), SpecText + "// tweaked by hand\n");
        await UiPreviewFixture.Git(fx.Repo, "commit", "-qam", "tweak the acceptance test");

        var e = await Assert.ThrowsAsync<FactoryRejectedException>(() => SecondRunAsync(fx.Repo));
        Assert.Contains(SpecPath, string.Join('\n', e.Errors));
        Assert.Contains("changed after", string.Join('\n', e.Errors));
    }

    [Fact]
    public async Task A_file_at_the_path_that_the_Factory_never_wrote_stops_the_run_names_it_and_says_what_to_do()
    {
        var fx = await UiPreviewFixture.CreateAsync();
        Directory.CreateDirectory(Path.Combine(fx.Repo, Path.GetDirectoryName(SpecPath)!));
        await File.WriteAllTextAsync(Path.Combine(fx.Repo, SpecPath), "// written by a person\n");
        await UiPreviewFixture.Git(fx.Repo, "add", "-A");
        await UiPreviewFixture.Git(fx.Repo, "commit", "-qm", "my own acceptance test");

        var e = await Assert.ThrowsAsync<FactoryRejectedException>(() => SecondRunAsync(fx.Repo));
        var text = string.Join('\n', e.Errors);
        Assert.Contains(SpecPath, text);
        Assert.Contains("did not write", text);
        Assert.Contains("rename or delete", text);    // what the person can do
        Assert.Contains("new run id", text);
    }

    [Fact]
    public async Task A_repo_built_with_the_Factory_on_another_machine_is_recognised_from_its_git_history_alone()
    {
        var fx = await EarlierRunMergedAsync();
        var clone = Path.Combine(Path.GetDirectoryName(fx.Repo)!, "other-machine");
        await GitOut(Path.GetDirectoryName(fx.Repo)!, "clone", "-q", fx.Repo, clone);
        await GitOut(clone, "config", "user.name", "someone-else");
        await GitOut(clone, "config", "user.email", "someone-else@localhost");
        Assert.False(Directory.Exists(Path.Combine(clone, ".factory")));   // nothing of the first machine's state is here

        var (replaced, integration, _) = await SecondRunAsync(clone, stateName: "other-machine-state");
        Assert.Equal([SpecPath], replaced);
        Assert.Equal(SpecV2, File.ReadAllText(Path.Combine(integration, SpecPath)));
    }

    [Fact]
    public async Task A_history_that_lost_the_seed_commit_is_refused_even_when_the_bytes_are_the_same()
    {
        // A repo built before records existed: a squash merge replaced the Factory's commit with a person's and no record exists, so nothing shows who wrote them.
        var fx = await UiPreviewFixture.CreateAsync();
        Directory.CreateDirectory(Path.Combine(fx.Repo, Path.GetDirectoryName(SpecPath)!));
        await File.WriteAllTextAsync(Path.Combine(fx.Repo, SpecPath), SpecText);
        await File.WriteAllTextAsync(Path.Combine(fx.Repo, FixturePath), FixtureText);
        await UiPreviewFixture.Git(fx.Repo, "add", "-A");
        await UiPreviewFixture.Git(fx.Repo, "commit", "-qm", "Add invoices screen (#12)");

        var e = await Assert.ThrowsAsync<FactoryRejectedException>(() => SecondRunAsync(fx.Repo));
        Assert.Contains(SpecPath, string.Join('\n', e.Errors));
    }

    [Fact]
    public async Task A_commit_with_the_Factory_s_message_that_also_changed_other_files_is_not_taken_as_the_Factory_s()
    {
        var fx = await UiPreviewFixture.CreateAsync();
        Directory.CreateDirectory(Path.Combine(fx.Repo, Path.GetDirectoryName(SpecPath)!));
        await File.WriteAllTextAsync(Path.Combine(fx.Repo, SpecPath), SpecText);
        await File.WriteAllTextAsync(Path.Combine(fx.Repo, "notes.txt"), "not a Factory file\n");
        await UiPreviewFixture.Git(fx.Repo, "add", "-A");
        await UiPreviewFixture.Git(fx.Repo, "commit", "-qm", Subject);

        await Assert.ThrowsAsync<FactoryRejectedException>(() => SecondRunAsync(fx.Repo));
    }

    [Fact]
    public async Task Line_endings_do_not_make_an_untouched_seed_look_edited_and_a_real_edit_is_still_seen()
    {
        // This repo checks the specs out with CRLF whatever the files hold: the folder differs from the Factory's bytes, git's copy does not.
        var f = await FreezeAsync();
        var (git, integration, fx) = await RepoAsync();
        await File.WriteAllTextAsync(Path.Combine(integration, ".gitattributes"), "tests/acceptance/** text eol=crlf\n");
        await git.CommitPathsAsync(integration, [".gitattributes"], "attributes", default);
        await AcceptanceSeed.SeedAsync(git, "r1", integration, f.Handover, f.RunDir, default);
        await UiPreviewFixture.Git(fx.Repo, "merge", "--ff-only", "factory/r1/integration");

        var (replaced, second, ws) = await SecondRunAsync(fx.Repo, stateName: "crlf-state");
        Assert.Equal([SpecPath], replaced);
        Assert.Equal("", await GitOut(second, "status", "--porcelain"));

        // Re-seeding the run that wrote them (its folder holds CRLF copies of the frozen text) leaves them alone.
        var again = await FreezeAsync();
        var firstWs = new GitWorkspace(fx.Repo, Path.Combine(_state, "ws3"));
        var third = await firstWs.EnsureIntegrationAsync("r3", "main", default);
        Assert.Contains("\r\n", File.ReadAllText(Path.Combine(third, SpecPath)));
        Assert.Empty(await AcceptanceSeed.SeedAsync(firstWs, "r3", third, again.Handover, again.RunDir, default));
        Assert.Equal("", await GitOut(third, "status", "--porcelain"));

        // A real edit in the folder, even in a CRLF checkout, is an edit.
        await File.WriteAllTextAsync(Path.Combine(third, SpecPath), SpecText.Replace("expect(1)", "expect(0)").Replace("\n", "\r\n"));
        await Assert.ThrowsAsync<FactoryRejectedException>(() => SecondRunAsyncOn(firstWs, third, SpecV2));
    }

    // --- the Factory squash-merges its own PRs: the seed commit never reaches the base branch, so the record committed with the files is the evidence ---

    /// Run r1 seeds the specs and its branch reaches main as ONE new commit with a person's message (a squash merge): the seed commit is not in main's history.
    private async Task<UiPreviewFixture> EarlierRunSquashedAsync(string? attributes = null)
    {
        var f = await FreezeAsync();
        var (git, integration, fx) = await RepoAsync();
        if (attributes is not null)
        {
            await File.WriteAllTextAsync(Path.Combine(integration, ".gitattributes"), attributes);
            await git.CommitPathsAsync(integration, [".gitattributes"], "attributes", default);
        }
        await AcceptanceSeed.SeedAsync(git, "r1", integration, f.Handover, f.RunDir, default);
        await UiPreviewFixture.Git(fx.Repo, "merge", "--squash", "factory/r1/integration");
        await UiPreviewFixture.Git(fx.Repo, "commit", "-qm", "[factory] Add booking screens (#41)");
        Assert.DoesNotContain("seed acceptance", await GitOut(fx.Repo, "log", "--format=%s", "main"));
        return fx;
    }

    private async Task<string> CloneAsync(UiPreviewFixture fx, string name = "other-machine")
    {
        var clone = Path.Combine(Path.GetDirectoryName(fx.Repo)!, name);
        await GitOut(Path.GetDirectoryName(fx.Repo)!, "clone", "-q", fx.Repo, clone);
        await GitOut(clone, "config", "user.name", "someone-else");
        await GitOut(clone, "config", "user.email", "someone-else@localhost");
        Assert.False(Directory.Exists(Path.Combine(clone, ".factory")));
        return clone;
    }

    [Fact]
    public async Task After_a_squash_merge_on_another_machine_an_untouched_Factory_copy_is_replaced()
    {
        var fx = await EarlierRunSquashedAsync();
        var clone = await CloneAsync(fx);

        var (replaced, integration, _) = await SecondRunAsync(clone, stateName: "other-machine-state");
        Assert.Equal([SpecPath], replaced);
        Assert.Equal(SpecV2, File.ReadAllText(Path.Combine(integration, SpecPath)));
        Assert.Equal("", await GitOut(integration, "status", "--porcelain"));
    }

    [Fact]
    public async Task After_a_squash_merge_a_copy_edited_by_hand_is_still_refused()
    {
        var fx = await EarlierRunSquashedAsync();
        await File.WriteAllTextAsync(Path.Combine(fx.Repo, SpecPath), SpecText + "// tweaked by hand\n");
        await UiPreviewFixture.Git(fx.Repo, "commit", "-qam", "tweak the acceptance test");

        var e = await Assert.ThrowsAsync<FactoryRejectedException>(async () => await SecondRunAsync(await CloneAsync(fx), stateName: "other-machine-state"));
        Assert.Contains(SpecPath, string.Join('\n', e.Errors));
        Assert.Contains("changed after", string.Join('\n', e.Errors));
    }

    [Fact]
    public async Task A_record_that_does_not_match_refuses_even_though_the_git_history_alone_would_accept()
    {
        var fx = await EarlierRunMergedAsync();    // fast-forward: the seed commit IS in history, so the history route would say yes
        await File.WriteAllTextAsync(Path.Combine(fx.Repo, AcceptanceSeed.RecordPath(SpecPath)), AcceptanceSeed.RecordText(SpecPath, "0000000000000000"));
        await UiPreviewFixture.Git(fx.Repo, "commit", "-qam", "touch the record");

        var e = await Assert.ThrowsAsync<FactoryRejectedException>(() => SecondRunAsync(fx.Repo));
        Assert.Contains(AcceptanceSeed.RecordPath(SpecPath), string.Join('\n', e.Errors));
        Assert.Contains("changed after", string.Join('\n', e.Errors));
    }

    [Theory]
    [InlineData("not json at all")]
    [InlineData("{\"version\":2,\"path\":\"tests/acceptance/bookings-ui/AC-1.spec.ts\",\"hash\":\"abc\"}")]
    [InlineData("{\"version\":1,\"path\":\"tests/acceptance/other.spec.ts\",\"hash\":\"abc\"}")]
    [InlineData("{\"version\":1,\"path\":\"tests/acceptance/bookings-ui/AC-1.spec.ts\"}")]
    [InlineData("[]")]
    public async Task An_unreadable_or_malformed_record_refuses_and_says_so(string record)
    {
        var fx = await EarlierRunMergedAsync();
        await File.WriteAllTextAsync(Path.Combine(fx.Repo, AcceptanceSeed.RecordPath(SpecPath)), record);
        await UiPreviewFixture.Git(fx.Repo, "commit", "-qam", "break the record");

        var e = await Assert.ThrowsAsync<FactoryRejectedException>(() => SecondRunAsync(fx.Repo));
        Assert.Contains("cannot be read", string.Join('\n', e.Errors));
        Assert.Contains(AcceptanceSeed.RecordPath(SpecPath), string.Join('\n', e.Errors));
    }

    [Fact]
    public async Task A_squash_merged_repo_with_CRLF_checkouts_replaces_an_untouched_copy_and_still_sees_an_edit()
    {
        var fx = await EarlierRunSquashedAsync("tests/acceptance/** text eol=crlf\n");
        var clone = await CloneAsync(fx);
        Assert.Contains("\r\n", File.ReadAllText(Path.Combine(clone, SpecPath)));   // the folder holds CRLF, git's copy is LF

        var (replaced, second, _) = await SecondRunAsync(clone, stateName: "crlf-state");
        Assert.Equal([SpecPath], replaced);
        Assert.Equal("", await GitOut(second, "status", "--porcelain"));

        await File.WriteAllTextAsync(Path.Combine(fx.Repo, SpecPath), SpecText.Replace("expect(1)", "expect(0)"));
        await UiPreviewFixture.Git(fx.Repo, "commit", "-qam", "edit");
        await Assert.ThrowsAsync<FactoryRejectedException>(async () => await SecondRunAsync(await CloneAsync(fx, "crlf-edited"), stateName: "crlf-state-2"));
    }

    [Fact]
    public async Task A_file_the_Factory_never_wrote_is_refused_after_a_squash_merge_too()
    {
        var fx = await UiPreviewFixture.CreateAsync();
        Directory.CreateDirectory(Path.Combine(fx.Repo, Path.GetDirectoryName(SpecPath)!));
        await File.WriteAllTextAsync(Path.Combine(fx.Repo, SpecPath), "// written by a person\n");
        await UiPreviewFixture.Git(fx.Repo, "add", "-A");
        await UiPreviewFixture.Git(fx.Repo, "commit", "-qm", "my own acceptance test (#7)");

        var e = await Assert.ThrowsAsync<FactoryRejectedException>(async () => await SecondRunAsync(await CloneAsync(fx), stateName: "other-machine-state"));
        Assert.Contains("did not write", string.Join('\n', e.Errors));
    }

    [Fact]
    public async Task A_file_already_committed_with_the_frozen_bytes_and_no_record_gets_one_so_a_later_run_can_replace_it_after_a_squash()
    {
        // Built before records existed: the bytes are the frozen ones, committed by a squash merge. This run changes nothing in the files,
        // adds the records, and the next run (a different spec) can then replace it.
        var fx = await UiPreviewFixture.CreateAsync();
        Directory.CreateDirectory(Path.Combine(fx.Repo, Path.GetDirectoryName(SpecPath)!));
        await File.WriteAllTextAsync(Path.Combine(fx.Repo, SpecPath), SpecText);
        await File.WriteAllTextAsync(Path.Combine(fx.Repo, FixturePath), FixtureText);
        await UiPreviewFixture.Git(fx.Repo, "add", "-A");
        await UiPreviewFixture.Git(fx.Repo, "commit", "-qm", "Add booking screens (#9)");

        var (replaced, integration, _) = await SecondRunAsync(fx.Repo, SpecText);
        Assert.Empty(replaced);
        Assert.Equal("", await GitOut(integration, "status", "--porcelain"));
        Assert.Equal(["tests/acceptance/bookings-ui/AC-1.spec.ts.seed.json", "tests/acceptance/fixture.ts.seed.json"],
            (await GitOut(integration, "show", "--name-only", "--format=", "HEAD")).Split('\n').Order().ToArray());

        await UiPreviewFixture.Git(fx.Repo, "merge", "--squash", "factory/r2/integration");
        await UiPreviewFixture.Git(fx.Repo, "commit", "-qm", "[factory] second (#10)");
        var (again, _, _) = await SecondRunAsync(await CloneAsync(fx), SpecV2, "later-state", "r3");
        Assert.Equal([SpecPath], again);
    }

    [Fact]
    public async Task The_record_is_not_a_spec_not_drift_not_a_test_and_not_a_change_to_judge_and_agents_cannot_write_it()
    {
        var fx = await EarlierRunSquashedAsync();
        var (replaced, integration, git) = await SecondRunAsync(fx.Repo, stateName: "drift-state");
        var f = await FreezeAsync(SpecV2, "r2");
        var record = AcceptanceSeed.RecordPath(SpecPath);
        Assert.Equal(AcceptanceSeed.RecordText(SpecPath, DesigncHandoverReader.Hash16(SpecV2)), File.ReadAllText(Path.Combine(integration, record)));   // updated on replacement
        Assert.True(File.Exists(Path.Combine(integration, AcceptanceSeed.RecordPath(FixturePath))));                                                       // other specs' records kept

        // not a spec: the drift check lists specs only, whether read from the worktree or from the base commit
        Assert.DoesNotContain(AcceptanceFiles.Hashes(integration), h => AcceptanceFiles.IsRecord(h.Path));
        var onBase = await git.AcceptanceOnBaseAsync("r2", "main", default);
        Assert.NotEmpty(onBase);
        Assert.DoesNotContain(onBase, h => AcceptanceFiles.IsRecord(h.Path));
        Assert.Empty(AcceptanceSpecs.driftFromBase(f.Handover.AcceptanceSpecs, ListModule.OfSeq(onBase.Select(a => Tuple.Create(a.Path, a.Hash))),
            ListModule.OfSeq(AcceptanceFiles.Hashes(integration).Select(a => Tuple.Create(a.Path, a.Hash)))));

        // not a change to judge when it is the Factory's own record, and one that says anything else is
        var seeded = AcceptanceSeed.UnchangedSeeded(integration, f.Handover);
        Assert.Contains(record, seeded);
        await File.WriteAllTextAsync(Path.Combine(integration, record), AcceptanceSeed.RecordText(SpecPath, "0000000000000000"));
        Assert.DoesNotContain(record, AcceptanceSeed.UnchangedSeeded(integration, f.Handover));

        // not a test: no runner's default pattern matches it
        Assert.DoesNotMatch(@"\.(test|spec)\.[cm]?[jt]sx?$", record);

        // an agent cannot write it: the handover protects tests/acceptance/**, and the workspace the agents get refuses
        Assert.Contains(f.Handover.ProtectedPaths, p => Core.Matches(p, record));
        var ws = new ScopedWorkspace(integration, [PathPatternModule.createOrFail("**")], f.Handover.ProtectedPaths.ToList(), [], new TurnSignals());
        Assert.StartsWith("DENIED", ws.WriteFile(record, AcceptanceSeed.RecordText(SpecPath, "1111111111111111")));
        Assert.StartsWith("DENIED", ws.DeleteFile(record));
        Assert.Equal(AcceptanceSeed.RecordText(SpecPath, "0000000000000000"), File.ReadAllText(Path.Combine(integration, record)));
    }

    private async Task SecondRunAsyncOn(GitWorkspace git, string integration, string specText)
    {
        var f = await FreezeAsync(specText, "r4");
        await AcceptanceSeed.SeedAsync(git, "r4", integration, f.Handover, f.RunDir, default);
    }
}
