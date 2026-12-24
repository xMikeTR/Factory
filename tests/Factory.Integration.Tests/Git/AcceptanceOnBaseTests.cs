using Factory.Core;
using Factory.Harness.Registry;
using Factory.Integration.Tests.Support;
using Microsoft.FSharp.Collections;
using Xunit;

namespace Factory.Integration.Tests.Git;

/// A second feature in the same app: the first feature's acceptance spec is on the base branch, the second handover carries only its own.
[Collection(ProcessEnvCollection.Name)]
public class AcceptanceOnBaseTests
{
    private const string One = "tests/acceptance/orders/AC-1.spec.ts";
    private const string Two = "tests/acceptance/orders/AC-2.spec.ts";
    private const string Later = "tests/acceptance/orders/AC-9.spec.ts";

    private static async Task WriteAsync(string dir, string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(dir, path))!);
        await File.WriteAllTextAsync(Path.Combine(dir, path), text);
    }

    private static List<SpecDrift> Judge(TeamHarness h, string integration, string run, IEnumerable<(string, string)> frozen)
    {
        var specs = frozen.Select(f => new AcceptanceSpec(f.Item1, Hash16.compute(f.Item2))).ToArray();
        var onBase = h.Services.Git.AcceptanceOnBaseAsync(run, "main", CancellationToken.None).GetAwaiter().GetResult();
        return [.. AcceptanceSpecs.driftFromBase(ListModule.OfArray(specs),
            ListModule.OfSeq(onBase.Select(b => Tuple.Create(b.Path, b.Hash))),
            ListModule.OfSeq(AcceptanceFiles.Hashes(integration).Select(a => Tuple.Create(a.Path, a.Hash))))];
    }

    /// Feature A merged to main; feature B's run is cut from it, seeds its own spec, and does its work. Returns the harness and B's integration worktree.
    private static async Task<(TeamHarness H, string Integration)> SecondFeatureAsync()
    {
        var h = await TeamHarness.CreateAsync(new ScriptedChatClient(), new Limits(3, 2));
        await WriteAsync(h.Repo, One, "// first feature\n");
        await h.GitIn(h.Repo, "add", "-A");
        await h.GitIn(h.Repo, "commit", "-q", "-m", "feature A");
        await h.Services.Git.EnsureIntegrationAsync("run-b", "main", CancellationToken.None);
        var integration = h.Services.Git.IntegrationPath("run-b");
        await WriteAsync(integration, Two, "// second feature\n"); // what the seed writes
        // main moves on after this run was cut: not part of its base
        await WriteAsync(h.Repo, Later, "// merged later\n");
        await h.GitIn(h.Repo, "add", "-A");
        await h.GitIn(h.Repo, "commit", "-q", "-m", "feature C");
        return (h, integration);
    }

    [Fact]
    public async Task An_earlier_feature_s_spec_unchanged_on_the_base_is_not_drift_but_the_strict_rule_would_call_it_added()
    {
        var (h, integration) = await SecondFeatureAsync();
        using var _ = h;
        Assert.Equal([One], (await h.Services.Git.AcceptanceOnBaseAsync("run-b", "main", CancellationToken.None)).Select(f => f.Path));
        Assert.Empty(Judge(h, integration, "run-b", [(Two, "// second feature\n")]));
        var strict = AcceptanceSpecs.drift(ListModule.OfArray([new AcceptanceSpec(Two, Hash16.compute("// second feature\n"))]),
            ListModule.OfSeq(AcceptanceFiles.Hashes(integration).Select(a => Tuple.Create(a.Path, a.Hash))));
        Assert.Equal([SpecDrift.NewAddedSpec(One)], strict);
    }

    [Fact]
    public async Task A_new_file_not_on_the_base_is_still_drift()
    {
        var (h, integration) = await SecondFeatureAsync();
        using var _ = h;
        await WriteAsync(integration, "tests/acceptance/orders/extra.spec.ts", "// by an agent\n");
        Assert.Equal([SpecDrift.NewAddedSpec("tests/acceptance/orders/extra.spec.ts")], Judge(h, integration, "run-b", [(Two, "// second feature\n")]));
    }

    [Fact]
    public async Task An_earlier_spec_modified_deleted_or_renamed_is_drift()
    {
        var (h, integration) = await SecondFeatureAsync();
        using var _ = h;
        await WriteAsync(integration, One, "// edited\n");
        Assert.Equal([SpecDrift.NewModifiedSpec(One)], Judge(h, integration, "run-b", [(Two, "// second feature\n")]));
        File.Delete(Path.Combine(integration, One));
        Assert.Equal([SpecDrift.NewMissingSpec(One)], Judge(h, integration, "run-b", [(Two, "// second feature\n")]));
        await WriteAsync(integration, "tests/acceptance/orders/AC-1-renamed.spec.ts", "// first feature\n");
        Assert.Equal([SpecDrift.NewMissingSpec(One), SpecDrift.NewAddedSpec("tests/acceptance/orders/AC-1-renamed.spec.ts")],
            Judge(h, integration, "run-b", [(Two, "// second feature\n")]).OrderBy(d => d.ToString().StartsWith("AddedSpec")));
    }

    [Fact]
    public async Task This_handover_s_own_file_missing_or_modified_is_still_drift()
    {
        var (h, integration) = await SecondFeatureAsync();
        using var _ = h;
        await WriteAsync(integration, Two, "// edited\n");
        Assert.Equal([SpecDrift.NewModifiedSpec(Two)], Judge(h, integration, "run-b", [(Two, "// second feature\n")]));
        File.Delete(Path.Combine(integration, Two));
        Assert.Equal([SpecDrift.NewMissingSpec(Two)], Judge(h, integration, "run-b", [(Two, "// second feature\n")]));
    }
}
