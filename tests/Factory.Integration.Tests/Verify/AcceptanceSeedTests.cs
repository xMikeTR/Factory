using Factory.Core;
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
        Assert.Equal(2, AcceptanceSeed.UnchangedSeeded(integration, f.Handover).Count);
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

    private async Task<(IReadOnlyList<string> Replaced, string Integration, GitWorkspace Git)> SecondRunAsync(string repo, string? specText = null, string stateName = "ws2")
    {
        var f = await FreezeAsync(specText ?? SpecV2, "r2");
        var git = new GitWorkspace(repo, Path.Combine(_state, stateName));
        var integration = await git.EnsureIntegrationAsync("r2", "main", default);
        return (await AcceptanceSeed.SeedAsync(git, "r2", integration, f.Handover, f.RunDir, default), integration, git);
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
        // The same files, but a squash merge replaced the Factory's commit with a person's: nothing shows who wrote them.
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

    private async Task SecondRunAsyncOn(GitWorkspace git, string integration, string specText)
    {
        var f = await FreezeAsync(specText, "r4");
        await AcceptanceSeed.SeedAsync(git, "r4", integration, f.Handover, f.RunDir, default);
    }
}
