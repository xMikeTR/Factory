using Factory.Core;
using Factory.Harness.Sandbox;
using Factory.S2.Git;
using Microsoft.FSharp.Collections;
using Microsoft.FSharp.Core;

namespace Factory.S2.Quality;

using Core = Factory.Core.Core;
using CoreQuality = Factory.Core.Quality;

/// What an allow-list check found: the pairs the task newly crosses, and the debt it lets through (pairs the baseline already crossed).
public sealed record AllowJudgement(IReadOnlyList<AllowViolation> New, IReadOnlyList<(ElementId From, ElementId To)> Debt)
{
    public static readonly AllowJudgement Empty = new([], []);

    /// The debt edge by edge, with the file of each (`Debt` is by pair): what IC7 checks against the files a task touched.
    public IReadOnlyList<AllowViolation> DebtEdges { get; init; } = [];

    public static AllowJudgement Of(FSharpList<AllowViolation> before, FSharpList<AllowViolation> current) =>
        new(AllowedEdges.newSince(before, current).ToList(), AllowedEdges.debt(before, current).Select(p => (p.Item1, p.Item2)).ToList())
        { DebtEdges = AllowedEdges.debtViolations(before, current).ToList() };

    /// IC7: the debt edges in files the task touched. They block like new violations (see `Blocking`); set by the task loop.
    public IReadOnlyList<AllowViolation> Legacy { get; init; } = [];

    /// What fails the task: its new violations, and the existing hard debt in files it changed.
    public IReadOnlyList<AllowViolation> Blocking => [.. New, .. Legacy];

    /// The failure text per blocking finding: the IC1 template, with existing debt in a touched file said plainly.
    public IReadOnlyList<string> Lines(Handover h) =>
        [.. New.Select(v => AllowedEdges.explain(h, v)), .. Legacy.Select(v => TouchedClean.explain(v.Edge.Source, AllowedEdges.explain(h, v)))];

    /// Adds another judgement's findings to this one.
    public AllowJudgement Plus(AllowJudgement other) =>
        new([.. New, .. other.New], [.. Debt, .. other.Debt]) { DebtEdges = [.. DebtEdges, .. other.DebtEdges] };

    /// IC7: the hard debt in files the task touched, which is no longer excused. Empty when nothing was touched.
    public IReadOnlyList<AllowViolation> InTouched(IEnumerable<string> touchedPaths) =>
        TouchedClean.blockingEdges(SetModule.OfSeq(touchedPaths), Core.ToList(DebtEdges)).ToList();
}

/// The ratchet for one task: what the task's diff did to the functions it touched, against the
/// integration branch as the baseline. C# (Roslyn), F# (FSharp.Compiler.Service) and TypeScript (ESLint in the sandbox); other languages join as adapters are added.
public static class QualityGate
{
    public static async Task<IReadOnlyList<QualityViolation>> EvaluateAsync(
        GitWorkspace git, string worktree, string runId, QualityThresholds thresholds, CancellationToken ct, ISandboxFactory? sandboxes = null, bool coverage = false)
    {
        var all = Diff.parse(await git.TaskDiffAsync(worktree, runId, ct)).Added;
        var added = all
            .Where(kv => IsMeasured(kv.Key) && File.Exists(Path.Combine(worktree, kv.Key)))
            .ToList();

        var baseline = new List<FunctionMetrics>();
        var current = new List<FunctionMetrics>();
        var changed = new List<ChangedRange>();
        foreach (var (file, lines) in added.Select(kv => (kv.Key, kv.Value)))
        {
            current.AddRange(Measure(file, await File.ReadAllTextAsync(Path.Combine(worktree, file), ct)));
            if (await git.BaseFileAsync(worktree, runId, file, ct) is { } before) baseline.AddRange(Measure(file, before));
            changed.AddRange(Ranges(file, lines));
        }
        // TypeScript: ESLint runs in the sandbox, current and baseline source under the same file name.
        var typescript = all.Where(kv => IsTypeScript(kv.Key) && File.Exists(Path.Combine(worktree, kv.Key))).ToList();
        var withCoverage = coverage && added.Count > 0;
        if (sandboxes is not null && (typescript.Count > 0 || withCoverage))
        {
            await using var sandbox = await sandboxes.ForTeamAsync("quality", worktree, ct);
            // Coverage of the current code only: a baseline without it is judged on cyclomatic and length, never CRAP.
            if (withCoverage) current = Cobertura.Join(current, await CoverageRunner.CollectAsync(sandbox, worktree, ct)).ToList();
            foreach (var (file, lines) in typescript.Select(kv => (kv.Key, kv.Value)))
            {
                current.AddRange(await EslintRunner.MeasureAsync(sandbox, worktree, file, null, ct));
                if (await git.BaseFileAsync(worktree, runId, file, ct) is { } before)
                    baseline.AddRange(await EslintRunner.MeasureAsync(sandbox, worktree, file, before, ct));
                changed.AddRange(Ranges(file, lines));
            }
        }
        return CoreQuality.check(thresholds, Core.ToList(baseline), Core.ToList(current), Core.ToList(changed)).ToList();
    }

    /// The lines of C# the task's diff added or changed, per file (what mutation judges).
    public static async Task<IReadOnlyList<ChangedRange>> ChangedRangesAsync(GitWorkspace git, string worktree, string runId, CancellationToken ct) =>
        Diff.parse(await git.TaskDiffAsync(worktree, runId, ct)).Added
            .Where(kv => kv.Key.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) && File.Exists(Path.Combine(worktree, kv.Key)))
            .SelectMany(kv => Ranges(kv.Key, kv.Value)).ToList();

    /// The allow-list ratchet for project references: references the diff added or changed that the design does not allow
    /// between two of its elements, minus the element pairs the baseline already crossed (those are debt, not this task's).
    public static async Task<IReadOnlyList<AllowViolation>> AllowedAsync(
        GitWorkspace git, string worktree, string runId, Handover handover, string? repo, CancellationToken ct)
    {
        var (before, current) = await AllowedJudgedAsync(git, worktree, runId, handover, repo, ct);
        return AllowedEdges.newSince(before, current).ToList();
    }

    /// The debt the ratchet lets through: element pairs the touched projects already crossed on the baseline and still cross.
    public static async Task<IReadOnlyList<(ElementId From, ElementId To)>> AllowedDebtAsync(
        GitWorkspace git, string worktree, string runId, Handover handover, string? repo, CancellationToken ct)
    {
        var (before, current) = await AllowedJudgedAsync(git, worktree, runId, handover, repo, ct);
        return AllowedEdges.debt(before, current).Select(p => (p.Item1, p.Item2)).ToList();
    }

    /// The project-reference verdict as one judgement: new violations, debt by pair and debt edge by edge.
    public static async Task<AllowJudgement> AllowedJudgementAsync(
        GitWorkspace git, string worktree, string runId, Handover handover, string? repo, CancellationToken ct)
    {
        var (before, current) = await AllowedJudgedAsync(git, worktree, runId, handover, repo, ct);
        return AllowJudgement.Of(before, current);
    }

    /// The design's verdict on the task-touched projects' references, as on the baseline and as in the worktree.
    private static async Task<(FSharpList<AllowViolation> Before, FSharpList<AllowViolation> Current)> AllowedJudgedAsync(
        GitWorkspace git, string worktree, string runId, Handover handover, string? repo, CancellationToken ct)
    {
        var projects = (await git.TaskPathsAsync(worktree, runId, ct))
            .Where(p => IsProjectFile(p) && File.Exists(Path.Combine(worktree, p))).ToList();
        var current = new List<CodeEdge>();
        var before = new List<CodeEdge>();
        foreach (var p in projects)
        {
            current.AddRange(CsprojEdges.Read(p, await File.ReadAllTextAsync(Path.Combine(worktree, p), ct)));
            if (await git.BaseFileAsync(worktree, runId, p, ct) is { } old) before.AddRange(CsprojEdges.Read(p, old));
        }
        return Judge(handover, FsOption(repo), EdgeKind.ProjectReference, before, current);
    }

    /// A C# or F# project file: both carry project references.
    private static bool IsProjectFile(string path) =>
        path.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".fsproj", StringComparison.OrdinalIgnoreCase);

    /// Judge baseline and current edges against the design's allow list (shared by the project, assembly and import checks).
    public static (FSharpList<AllowViolation> Before, FSharpList<AllowViolation> Current) Judge(
        Handover handover, FSharpOption<string> repo, EdgeKind kind, IEnumerable<CodeEdge> before, IEnumerable<CodeEdge> current) =>
        (AllowedEdges.violations(handover, repo, kind, Core.ToList(before)), AllowedEdges.violations(handover, repo, kind, Core.ToList(current)));

    public static FSharpOption<string> FsOption(string? s) => s is null ? FSharpOption<string>.None : FSharpOption<string>.Some(s);

    /// Test files the task touched that assert less than they did on the integration branch (deleted ones count as zero).
    public static async Task<IReadOnlyList<AssertionDrop>> AssertionsAsync(GitWorkspace git, string worktree, string runId, CancellationToken ct)
    {
        var files = new List<Tuple<string, FSharpOption<string>, FSharpOption<string>>>();
        foreach (var p in (await git.TaskPathsAsync(worktree, runId, ct)).Where(AssertionGuard.isTestFile))
        {
            var full = Path.Combine(worktree, p);
            var now = File.Exists(full) ? FSharpOption<string>.Some(await File.ReadAllTextAsync(full, ct)) : FSharpOption<string>.None;
            var before = await git.BaseFileAsync(worktree, runId, p, ct) is { } old ? FSharpOption<string>.Some(old) : FSharpOption<string>.None;
            files.Add(Tuple.Create(p, before, now));
        }
        return AssertionGuard.check(Core.ToList(files)).ToList();
    }

    /// Project references the diff added or changed that a hand-written rule in the policy forbids, minus those the baseline already had.
    public static async Task<IReadOnlyList<RuleViolation>> ForbiddenAsync(
        GitWorkspace git, string worktree, string runId, IReadOnlyList<ForbiddenDependency> rules, CancellationToken ct)
    {
        if (rules.Count == 0) return [];
        var current = new List<CodeEdge>();
        var before = new List<CodeEdge>();
        foreach (var p in (await git.TaskPathsAsync(worktree, runId, ct))
            .Where(p => IsProjectFile(p) && File.Exists(Path.Combine(worktree, p))))
        {
            current.AddRange(CsprojEdges.Read(p, await File.ReadAllTextAsync(Path.Combine(worktree, p), ct)));
            if (await git.BaseFileAsync(worktree, runId, p, ct) is { } old) before.AddRange(CsprojEdges.Read(p, old));
        }
        var judge = (IEnumerable<CodeEdge> edges) => Fitness.forbidden(Core.ToList(rules), Core.ToList(edges));
        return Fitness.newRuleViolationsSince(judge(before), judge(current)).ToList();
    }

    /// C# (Roslyn) and F# (FSharp.Compiler.Service) are measured in-process; TypeScript goes through ESLint in the sandbox.
    private static bool IsMeasured(string path) =>
        path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".fs", StringComparison.OrdinalIgnoreCase);

    private static IReadOnlyList<FunctionMetrics> Measure(string file, string source) =>
        file.EndsWith(".fs", StringComparison.OrdinalIgnoreCase)
            ? Factory.Quality.FSharp.FSharpMetrics.measure(file, source).ToList()
            : CSharpMetrics.Measure(file, source);

    private static bool IsTypeScript(string path) =>
        path.EndsWith(".ts", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".tsx", StringComparison.OrdinalIgnoreCase);

    private static IEnumerable<ChangedRange> Ranges(string file, IEnumerable<int> lines)
    {
        int? first = null, last = null;
        foreach (var n in lines.Order())
        {
            if (last is { } l && n == l + 1) { last = n; continue; }
            if (first is { } f) yield return new ChangedRange(file, f, last!.Value);
            first = last = n;
        }
        if (first is { } f2) yield return new ChangedRange(file, f2, last!.Value);
    }
}
