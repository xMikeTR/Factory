using Factory.Core;
using Factory.S2.Git;
using Microsoft.FSharp.Collections;
using Microsoft.FSharp.Core;

namespace Factory.S2.Quality;

using Core = Factory.Core.Core;

/// What an invariant check found: the findings the change adds (the ratchet's "new") and the debt it lets through (already on the baseline).
public sealed record InvariantJudgement(IReadOnlyList<InvariantFinding> New, IReadOnlyList<InvariantFinding> Debt)
{
    public static readonly InvariantJudgement Empty = new([], []);

    /// New findings of hard invariants: these fail the gate.
    public IReadOnlyList<InvariantFinding> Hard => New.Where(f => f.Invariant.Severity.IsHard).ToList();

    /// New findings of soft invariants: advisory, never blocking.
    public IReadOnlyList<InvariantFinding> Soft => New.Where(f => f.Invariant.Severity.IsSoft).ToList();

    /// IC7: hard-invariant debt. The task judge reads only the files the task changed, so every debt finding sits in a touched file;
    /// it is no longer excused (soft debt stays advisory). Blocks like a new hard finding.
    public IReadOnlyList<InvariantFinding> Legacy =>
        TouchedClean.blocking(SetModule.OfSeq(Debt.Select(f => f.File)), Core.ToList(Debt.Select(TouchedClean.ofInvariant))).Select(f => f.Item).ToList();
}

/// The model's invariants (`invariants.json`) judged over source files, with the same ratchet as the allow list. Kept apart from QualityGate
/// so the gates that call it (verify, check_quality, `arch check`) only add one call each, and so a per-file check can use `ForFile`.
public static class InvariantGate
{
    private static FSharpOption<string> Opt(string? s) => QualityGate.FsOption(s);

    /// Judge baseline and current (path, text) files against the handover's invariants.
    public static InvariantJudgement Judge(Handover handover, string? repo, IEnumerable<(string Path, string Text)> before, IEnumerable<(string Path, string Text)> current)
    {
        if (handover.Invariants.IsEmpty) return InvariantJudgement.Empty;
        var (b, c) = (Core.ToList(before.Select(f => Tuple.Create(f.Path, f.Text))), Core.ToList(current.Select(f => Tuple.Create(f.Path, f.Text))));
        var was = Invariants.findings(handover, Opt(repo), b);
        var now = Invariants.findings(handover, Opt(repo), c);
        return new InvariantJudgement(Invariants.newSince(was, now).ToList(), Invariants.debt(was, now).ToList());
    }

    /// The findings in one file's text, for a check that has the file in hand (a per-file gate): every invariant that applies, hard and soft.
    public static IReadOnlyList<InvariantFinding> ForFile(Handover handover, string? repo, string path, string text) =>
        handover.Invariants.IsEmpty ? [] : Invariants.findings(handover, Opt(repo), Core.ToList([Tuple.Create(path, text)])).ToList();

    /// The ratchet for one task: the files its diff touched, as they are in the worktree against as they were on the integration branch.
    public static async Task<InvariantJudgement> TaskAsync(GitWorkspace git, string worktree, string runId, Handover handover, string? repo, CancellationToken ct)
    {
        if (handover.Invariants.IsEmpty) return InvariantJudgement.Empty;
        var before = new List<(string, string)>();
        var current = new List<(string, string)>();
        foreach (var path in await git.TaskPathsAsync(worktree, runId, ct))
        {
            // Only a file some invariant can judge is read (or fetched from git): other languages and out-of-scope paths cost nothing.
            if (!Invariants.supports(path) || !handover.Invariants.Any(i => Invariants.applies(handover, Opt(repo), i, path))) continue;
            var full = Path.Combine(worktree, path);
            if (File.Exists(full)) current.Add((path, await File.ReadAllTextAsync(full, ct)));
            if (await git.BaseFileAsync(worktree, runId, path, ct) is { } old) before.Add((path, old));
        }
        return Judge(handover, repo, before, current);
    }

    private static readonly string[] SourceExtensions = [".cs", ".fs", ".fsx", ".ts", ".tsx", ".mts", ".cts", ".js", ".jsx", ".mjs", ".cjs"];

    /// Every source file under root (repo-relative, forward slashes) with its text, leaving out build and dependency folders. For a whole-tree check.
    public static IEnumerable<(string Path, string Text)> ReadTree(string root)
    {
        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.Count > 0)
        {
            var dir = pending.Pop();
            foreach (var sub in Directory.EnumerateDirectories(dir))
                if (!TsImportEdges.ExcludedDirs.Contains(System.IO.Path.GetFileName(sub))) pending.Push(sub);
            foreach (var file in Directory.EnumerateFiles(dir).Where(f => SourceExtensions.Contains(System.IO.Path.GetExtension(f), StringComparer.OrdinalIgnoreCase)))
                yield return (System.IO.Path.GetRelativePath(root, file).Replace('\\', '/'), File.ReadAllText(file));
        }
    }

    /// Findings a baseline file lists as debt (`{"invariants":{"debt":[{"repo","invariant","file","text"}]}}`, a saved `arch check --json`), as findings of the
    /// handover's invariants, each with the `--repo` alias it was saved under (null for a single-repo check). Entries naming an invariant the handover does not have are dropped.
    public static IReadOnlyList<(string? Repo, InvariantFinding Finding)> FromBaseline(Handover handover, IEnumerable<(string Invariant, string? Repo, string File, string Text)> entries) =>
        entries.Select(e => (e.Repo, Inv: handover.Invariants.FirstOrDefault(i => i.Id == e.Invariant), e.File, e.Text))
            .Where(x => x.Inv is not null)
            .Select(x => (x.Repo, new InvariantFinding(x.Inv!, x.File, 0, x.Text))).ToList();

    /// The failure text per blocking finding of a task: new hard ones as the IC1 template, existing hard debt with the touched-file note.
    public static List<string> BlockingLines(InvariantJudgement found) =>
        [.. Lines(found.Hard), .. found.Legacy.Select(f => TouchedClean.explain(f.File, Invariants.explain(f)))];

    /// The explained findings, hard first then soft, one block each.
    public static List<string> Lines(IEnumerable<InvariantFinding> found) =>
        found.OrderBy(f => f.Invariant.Severity.IsHard ? 0 : 1).Select(Invariants.explain).ToList();
}
