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
            $"  - {{ path: \"{SpecPath}\", hash: {DesigncHandoverReader.Hash16(SpecText)} }}\n" +
            $"  - {{ path: \"{FixturePath}\", hash: {DesigncHandoverReader.Hash16(FixtureText)} }}\n");
        return dir;
    }

    private sealed record Frozen(string Json, Handover Handover, string RunDir);

    private async Task<Frozen> FreezeAsync()
    {
        var json = await HandoverInput.ResolveAsync(await HandoverDirAsync(), _state, default);
        var handover = Core.ParseHandover(await File.ReadAllTextAsync(json));
        var runDir = Path.Combine(_state, "runs", "r1");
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
}
