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
            if (!FileSizeModule.isMeasured(ListModule.OfSeq(generated), path)) continue;
            var full = Path.Combine(worktree, path);
            if (!File.Exists(full)) continue;
            var lines = FileSizeModule.countLines(await File.ReadAllTextAsync(full, ct));
            if (lines <= limit) continue; // only a file over the limit can be a violation: skip the baseline read
            var before = await git.BaseFileAsync(worktree, runId, from ?? path, ct);
            sizes.Add(new FileSize(path, lines, before is null ? FSharpOption<int>.None : FSharpOption<int>.Some(FileSizeModule.countLines(before))));
        }
        return FileSizeModule.check(limit, ListModule.OfSeq(sizes)).ToList();
    }

    /// Whether some write glob covers a sibling file beside this one (a split has somewhere to go).
    public static bool CanSplitBeside(string path, IEnumerable<PathPattern> writable)
    {
        var dir = path.Contains('/') ? path[..(path.LastIndexOf('/') + 1)] : "";
        var probe = dir + "split-part" + Path.GetExtension(path);
        return writable.Any(p => PathPatternModule.matches(p, probe));
    }

    /// The block text for the next brief: one line per violation, written for the agent.
    public static string Text(IEnumerable<FileSizeViolation> violations, IEnumerable<PathPattern> writable)
    {
        var w = writable.ToList();
        return "File size: these files are over the limit and the task may not leave them so.\n"
            + string.Join("\n", violations.Select(v => FileSizeModule.message(CanSplitBeside(v.File.Path, w), v)));
    }
}
