using Factory.Core;
using Factory.Harness.Registry;

namespace Factory.S2;

/// Seeds the handover's frozen acceptance specs (and the fixtures they import) into the integration branch of the repo that holds the UI,
/// once, by the Factory: the same way UiContractSeed seeds the ui-contract files. The run's own copy (`{runDir}/acceptance-specs`, hash-checked
/// at freeze) is the source. A file the repo already holds with identical bytes is left alone. One that differs is replaced when git history
/// shows the Factory seeded exactly those bytes earlier (GitWorkspace.SeededCopyAsync), and is otherwise a refusal, because the repo
/// would then be judged against a spec the design never approved. The drift check (FrozenSpecsChangedAsync) keeps judging them afterwards,
/// and `tests/acceptance/**` is a protected path, so agents cannot touch them.
public static class AcceptanceSeed
{
    /// Returns the paths of earlier Factory-seeded copies it replaced (the caller logs them).
    public static async Task<IReadOnlyList<string>> SeedAsync(Git.GitWorkspace git, string runId, string integration, Handover handover, string runDir, CancellationToken ct)
    {
        var source = HandoverInput.RunSpecsFolder(runDir);
        var written = new List<string>();
        var replaced = new List<string>();
        var refused = new List<string>();
        foreach (var spec in handover.AcceptanceSpecs)
        {
            var from = Path.Combine(source, spec.Path);
            if (!File.Exists(from))
                throw new FactoryRejectedException("a frozen acceptance spec is missing from the run", [$"{spec.Path} (expected at {from}); freeze the handover directory again with 'run --handover <dir>'"]);
            var to = Path.Combine(integration, spec.Path);
            if (!File.Exists(to)) { written.Add(spec.Path); continue; }
            if (DesigncHandoverReader.Hash16(await File.ReadAllTextAsync(to, ct)) == spec.Hash) continue;
            var (unchanged, whyNot) = await git.SeededCopyAsync(integration, spec.Path, spec.Hash, ct);
            if (unchanged) continue; // git's copy is the frozen one; only this folder's line endings differ
            if (whyNot is null) { written.Add(spec.Path); replaced.Add(spec.Path); }
            else refused.Add($"{spec.Path}: {whyNot}");
        }
        if (refused.Count > 0)
            throw new FactoryRejectedException("the repository already holds acceptance specs that differ from the frozen ones",
                [.. refused, "nothing was started and nothing was overwritten: rename or delete those files on the base branch and commit that (the run seeds its own frozen copies), then start again with a new run id"]);
        foreach (var path in written)
        {
            var to = Path.Combine(integration, path);
            Directory.CreateDirectory(Path.GetDirectoryName(to)!);
            await File.WriteAllTextAsync(to, await File.ReadAllTextAsync(Path.Combine(source, path), ct), ct);
        }
        if (written.Count > 0) await git.CommitPathsAsync(integration, written, $"{Git.GitWorkspace.AcceptanceSeedSubject}{runId}", ct);
        return replaced;
    }

    /// The frozen paths whose bytes in the integration worktree still equal the frozen hash: the Factory's own files, not a change to judge.
    public static HashSet<string> UnchangedSeeded(string integration, Handover handover) =>
        [.. handover.AcceptanceSpecs.Where(a => File.Exists(Path.Combine(integration, a.Path))
            && DesigncHandoverReader.Hash16(File.ReadAllText(Path.Combine(integration, a.Path))) == a.Hash).Select(a => a.Path)];
}
