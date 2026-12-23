using Factory.Core;
using Factory.Harness.Registry;

namespace Factory.S2;

/// Seeds the handover's frozen acceptance specs (and the fixtures they import) into the integration branch of the repo that holds the UI,
/// once, by the Factory: the same way UiContractSeed seeds the ui-contract files. The run's own copy (`{runDir}/acceptance-specs`, hash-checked
/// at freeze) is the source. A file the repo already holds with identical bytes is left alone; one that differs is a refusal, because the repo
/// would then be judged against a spec the design never approved. The drift check (FrozenSpecsChangedAsync) keeps judging them afterwards,
/// and `tests/acceptance/**` is a protected path, so agents cannot touch them.
public static class AcceptanceSeed
{
    public static async Task SeedAsync(Git.GitWorkspace git, string runId, string integration, Handover handover, string runDir, CancellationToken ct)
    {
        var source = HandoverInput.RunSpecsFolder(runDir);
        var written = new List<string>();
        var differing = new List<string>();
        foreach (var spec in handover.AcceptanceSpecs)
        {
            var from = Path.Combine(source, spec.Path);
            if (!File.Exists(from))
                throw new FactoryRejectedException("a frozen acceptance spec is missing from the run", [$"{spec.Path} (expected at {from}); freeze the handover directory again with 'run --handover <dir>'"]);
            var text = await File.ReadAllTextAsync(from, ct);
            var to = Path.Combine(integration, spec.Path);
            if (File.Exists(to))
            {
                if (DesigncHandoverReader.Hash16(await File.ReadAllTextAsync(to, ct)) != spec.Hash) differing.Add(spec.Path);
                continue;
            }
            Directory.CreateDirectory(Path.GetDirectoryName(to)!);
            await File.WriteAllTextAsync(to, text, ct);
            written.Add(spec.Path);
        }
        if (differing.Count > 0)
            throw new FactoryRejectedException("the repository already holds acceptance specs that differ from the frozen ones",
                [.. differing.Select(d => $"{d} differs from the handover's frozen copy"), "remove or revert them on the base branch (the run seeds the frozen specs itself), then start again"]);
        if (written.Count > 0) await git.CommitPathsAsync(integration, written, $"factory: seed acceptance specs for {runId}", ct);
    }

    /// The frozen paths whose bytes in the integration worktree still equal the frozen hash: the Factory's own files, not a change to judge.
    public static HashSet<string> UnchangedSeeded(string integration, Handover handover) =>
        [.. handover.AcceptanceSpecs.Where(a => File.Exists(Path.Combine(integration, a.Path))
            && DesigncHandoverReader.Hash16(File.ReadAllText(Path.Combine(integration, a.Path))) == a.Hash).Select(a => a.Path)];
}
