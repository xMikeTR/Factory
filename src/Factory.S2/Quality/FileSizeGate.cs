using Factory.Harness.Policy;
using Factory.Core;
using Factory.S2.Git;
using Microsoft.FSharp.Collections;
using Microsoft.FSharp.Core;

namespace Factory.S2.Quality;

/// The file-size ratchet for one task: the files it wrote, now against the integration branch (the same baseline
/// the function ratchet uses). A file git sees as renamed keeps its old path's size as its baseline.
public static class FileSizeGate
{
    public static async Task<IReadOnlyList<FileSizeViolation>> EvaluateAsync(
        GitWorkspace git, string worktree, string runId, int limit, IReadOnlyList<string> generated, CancellationToken ct)
    {
        var sizes = new List<FileSize>();
        foreach (var (path, from) in await git.TaskChangesAsync(worktree, runId, ct))
        {
            var gen = ListModule.OfSeq(generated);
            if (!FileSizeModule.isCovered(gen, path)) continue;
            var full = Path.Combine(worktree, path);
            if (!File.Exists(full)) continue;
            var lines = FileSizeModule.countLines(await File.ReadAllTextAsync(full, ct));
            if (lines <= limit) continue; // only a file over the limit can be a violation: skip the baseline read
            var before = await git.BaseFileAsync(worktree, runId, from ?? path, ct);
            // A name (vendor/, fixtures/, .d.ts) only exempts a file that was already there under such a name.
            if (!FileSizeModule.isMeasuredChange(gen, path, before is null ? FSharpOption<string>.None : FSharpOption<string>.Some(from ?? path))) continue;
            sizes.Add(new FileSize(path, lines, before is null ? FSharpOption<int>.None : FSharpOption<int>.Some(FileSizeModule.countLines(before))));
        }
        return FileSizeModule.check(limit, ListModule.OfSeq(sizes)).ToList();
    }

    /// Existing measured files at or near the limit on the base branch (path -> lines), read at the edge for the plan check, which
    /// stays pure. Empty when the rule is off. Paths are relative to their repo; a task is single-repo, so a clash is a false hit only.
    public static async Task<IReadOnlyDictionary<string, int>> NearLimitAsync(
        IEnumerable<GitWorkspace> gits, string runId, string baseBranch, int limit, CancellationToken ct)
    {
        var found = new Dictionary<string, int>();
        foreach (var git in gits.Distinct())
        {
            await using var baseline = await git.BaselineCheckoutAsync(runId, ct, baseBranch);
            foreach (var path in (await git.RepoFilesAsync(baseline.Path, ct)).Where(p => FileSizeModule.isMeasured(FSharpList<string>.Empty, p)).Take(20000))
            {
                var full = Path.Combine(baseline.Path, path);
                if (!File.Exists(full)) continue;
                var lines = FileSizeModule.countLines(await File.ReadAllTextAsync(full, ct));
                if (lines * 10 >= limit * 9) found[path] = lines;
            }
        }
        return found;
    }

    /// Whether some write glob covers a sibling file beside this one (a split has somewhere to go).
    public static bool CanSplitBeside(string path, IEnumerable<PathPattern> writable)
    {
        var probes = FileSizeModule.siblingProbes(path).ToList();
        return writable.Any(p => probes.Any(probe => PathPatternModule.matches(p, probe)));
    }

    /// The block text for the next brief: one line per violation, written for the agent.
    public static string Text(IEnumerable<FileSizeViolation> violations, IEnumerable<PathPattern> writable)
    {
        var w = writable.ToList();
        return "File size: these files are over the limit and the task may not leave them so.\n"
            + string.Join("\n", violations.Select(v => FileSizeModule.message(CanSplitBeside(v.File.Path, w), v)));
    }

    /// Existing files at or near the file-size limit, for the plan check (null when the rule does not block).
    public static async Task<IReadOnlyDictionary<string, int>?> NearLimitFilesAsync(FactoryServices svc, string runId, CancellationToken ct) =>
        svc.Settings.Verify.FileSizeRule.Mode == QualityMode.Block
            ? await NearLimitAsync(svc.RepoGits.Values.Append(svc.Git), runId, svc.Settings.Workspace.BaseBranch, svc.Settings.Verify.FileSizeRule.MaxLines, ct)
            : null;
}
