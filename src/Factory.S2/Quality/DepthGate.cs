using Factory.Core;
using Factory.S2.Git;
using Microsoft.FSharp.Collections;
using Microsoft.FSharp.Core;

namespace Factory.S2.Quality;

/// The depth report for one task: the C# files it wrote, now against the integration branch (the same baseline the
/// file-size ratchet uses). Report mode only: the result is for the PR and never blocks.
public static class DepthGate
{
    public static async Task<DepthReport> EvaluateAsync(
        GitWorkspace git, string worktree, string runId, DepthThresholds thresholds, IReadOnlyList<PathPattern> testWrites, IReadOnlyList<string> generated, CancellationToken ct)
    {
        var gen = ListModule.OfSeq(generated);
        var files = new List<Tuple<DepthMetrics, FSharpOption<DepthMetrics>>>();
        foreach (var (path, from) in await git.TaskChangesAsync(worktree, runId, ct))
        {
            if (!path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) || IsTest(path, testWrites) || !FileSizeModule.isCovered(gen, path)) continue;
            var full = Path.Combine(worktree, path);
            if (!File.Exists(full)) continue;
            var now = CSharpDepth.Measure(path, await File.ReadAllTextAsync(full, ct));
            if (Depth.reasons(thresholds, now).IsEmpty) continue; // only a flagged file can be a finding: skip the baseline read
            var before = await git.BaseFileAsync(worktree, runId, from ?? path, ct);
            // A name (vendor/, fixtures/, .g.cs) only exempts a file that was already there under such a name, as in FileSizeGate.
            if (!FileSizeModule.isMeasuredChange(gen, path, before is null ? FSharpOption<string>.None : FSharpOption<string>.Some(from ?? path))) continue;
            files.Add(Tuple.Create(now, before is null ? FSharpOption<DepthMetrics>.None : FSharpOption<DepthMetrics>.Some(CSharpDepth.Measure(path, before))));
        }
        return Depth.check(thresholds, ListModule.OfSeq(files));
    }

    /// Never throws for a recoverable failure (a locked or unreadable file, a git hiccup): the report is advisory, so the
    /// caller gets the reason instead and carries on with its other gates. Cancellation still propagates.
    public static async Task<(DepthReport? Report, string? Error)> TryEvaluateAsync(
        GitWorkspace git, string worktree, string runId, DepthThresholds thresholds, IReadOnlyList<PathPattern> testWrites, IReadOnlyList<string> generated, CancellationToken ct)
    {
        try { return (await EvaluateAsync(git, worktree, runId, thresholds, testWrites, generated, ct), null); }
        catch (Exception e) when (e is not OperationCanceledException) { return (null, $"{e.GetType().Name}: {e.Message}"); }
    }

    /// Test code (the task's declared testWrites, else the naming convention) is judged by its own rules: a test class is full of one-line helpers on purpose.
    private static bool IsTest(string path, IReadOnlyList<PathPattern>? testWrites = null) =>
        (testWrites ?? []).Any(w => PathPatternModule.matches(w, path.Replace('\\', '/'))) ||
        path.Replace('\\', '/').Split('/') is var parts && (parts.Any(p => p.Equals("tests", StringComparison.OrdinalIgnoreCase) || p.EndsWith(".Tests", StringComparison.Ordinal))
            || parts[^1].EndsWith("Tests.cs", StringComparison.Ordinal));

    /// Measures every hand-written C# file under a directory (for calibration and the self-run), flagged files only, worst first.
    public static IReadOnlyList<DepthFinding> Scan(string root, DepthThresholds thresholds) =>
        Directory.EnumerateFiles(root, "*.cs", SearchOption.AllDirectories)
            .Select(f => Path.GetRelativePath(root, f))
            .Where(p => !IsTest(p) && FileSizeModule.isMeasured(FSharpList<string>.Empty, p))
            .Select(p => CSharpDepth.Measure(p, File.ReadAllText(Path.Combine(root, p))))
            .Select(m => new DepthFinding(m, Depth.reasons(thresholds, m), FSharpOption<DepthMetrics>.None))
            .Where(f => !f.Reasons.IsEmpty)
            .OrderByDescending(f => f.Metrics.PassThroughs.Length).ThenBy(f => f.Metrics.File, StringComparer.Ordinal)
            .ToList();
}
