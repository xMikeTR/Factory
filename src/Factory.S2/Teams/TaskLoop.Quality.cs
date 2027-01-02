using System.Text.Json;
using Factory.Core;
using Factory.Harness.Policy;
using Factory.S2.Quality;
using Factory.Harness;
using Factory.Harness.Telemetry;
using Factory.S2.Verify;
using Microsoft.FSharp.Collections;
using Microsoft.FSharp.Core;

namespace Factory.S2.Teams;

using Core = Factory.Core.Core;

/// The task's quality gates: the function ratchet, the design allow list and the file-size ratchet. Split out of TeamRunner.cs (TaskLoop),
/// which is over the file-size limit itself and may not grow.
internal sealed partial class TaskLoop
{
    /// The quality ratchet over the task's diff. Block mode returns a failing outcome that joins the
    /// green ones (so it is refused and reaches the next brief); report mode only writes the ledger row.
    private async Task<VerifyOutcome?> QualityOutcomeAsync(int attempt, EdgeReads reads, CancellationToken ct)
    {
        if (Svc.Settings.Verify.QualityPolicy is not { Mode: not QualityMode.Off } policy) return null;
        var started = DateTime.UtcNow;
        var lines = await QualityLinesAsync(policy, reads, ct);
        if (lines.Count == 0)
        {
            if (policy.Mode == QualityMode.Report) await Svc.LogAsync(RunId, "quality", LedgerKinds.Verify, "clean", JsonSerializer.Serialize(new { attempt }), _teamId, _taskId, ct);
            return null;
        }
        var block = policy.Mode == QualityMode.Block;
        await Svc.LogAsync(RunId, "quality", LedgerKinds.Verify, block ? "blocked" : "reported",
            JsonSerializer.Serialize(new { attempt, violations = lines }), _teamId, _taskId, ct);
        return block ? new VerifyOutcome("quality", 1, (long)(DateTime.UtcNow - started).TotalMilliseconds,
            "The change leaves code harder to maintain than the policy allows. Simplify it (extract, flatten, remove branches):\n" + string.Join("\n", lines)) : null;
    }

    /// The design's allow list over the task's diff (project references, cross-assembly type use, TS imports). The mode is the task's
    /// repo's `quality.allowList`, else the global `quality.mode`. Report logs and lets the task through; block fails verify. Either way
    /// the line names the missing relationship. Pairs the baseline already crossed are debt: ledgered once as `asbuilt_edge`.
    private async Task<VerifyOutcome?> AllowListOutcomeAsync(int attempt, EdgeReads reads, CancellationToken ct)
    {
        if (Svc.Settings.Verify.QualityPolicy is not { Mode: not QualityMode.Off } policy) return null;
        var started = DateTime.UtcNow;
        var repo = Repo;
        var found = await AllowedAsync(reads, repo, ct);
        foreach (var (from, to) in found.Debt)
            if (_debtLogged.Add((from, to)))
                await Svc.LogAsync(RunId, "quality", LedgerKinds.AsBuiltEdge, "debt",
                    JsonSerializer.Serialize(new { from = from.Value, to = to.Value }), _teamId, _taskId, ct);
        var mode = policy.AllowList?.ModeFor(repo) ?? policy.Mode;
        if (mode == QualityMode.Off) return null;
        var block = mode == QualityMode.Block;
        if (found.Blocking.Count == 0)
        {
            if (mode == QualityMode.Report) await Svc.LogAsync(RunId, "allow_list", LedgerKinds.Verify, "clean", JsonSerializer.Serialize(new { attempt }), _teamId, _taskId, ct);
            return null;
        }
        var kind = (EdgeKind k) => k.IsProjectReference ? "project" : k.IsAssemblyUse ? "assembly" : "import";
        await Svc.LogAsync(RunId, "allow_list", LedgerKinds.Verify, block ? "blocked" : "reported",
            JsonSerializer.Serialize(new
            {
                attempt, repo = repo ?? ".", mode = block ? "block" : "report",
                violations = found.Blocking.Select(v => new { kind = kind(v.Kind), source = v.Edge.Source, target = v.Edge.Target, from = v.FromElement.Value, to = v.ToElement.Value, origin = found.Legacy.Contains(v) ? "existing_debt_in_touched_file" : "translation_error" })
            }), _teamId, _taskId, ct);
        if (!block)
        {
            foreach (var (from, to) in found.Blocking.Select(v => (v.FromElement, v.ToElement)).Distinct())
                if (_debtLogged.Add((from, to)))
                    await Svc.LogAsync(RunId, "quality", LedgerKinds.AsBuiltEdge, "reported",
                        JsonSerializer.Serialize(new { from = from.Value, to = to.Value }), _teamId, _taskId, ct);
            return null;
        }
        return new VerifyOutcome("allow_list", 1, (long)(DateTime.UtcNow - started).TotalMilliseconds,
            "The change adds dependencies the design does not allow, or leaves them in a file it touched (translation_error: the code must follow the design). Remove each one and follow its Fix line:\n"
            + string.Join("\n\n", found.Lines(handover)));
    }

    private async Task<List<string>> QualityLinesAsync(QualityPolicy policy, EdgeReads reads, CancellationToken ct) =>
    [
        .. (await QualityGate.EvaluateAsync(Svc.Git, Worktree, RunId, policy.Thresholds, ct, Svc.Sandboxes, policy.Coverage)).Select(QualityLine),
        .. (await QualityGate.ForbiddenAsync(Svc.Git, Worktree, RunId, policy.Forbid, ct)).Select(RuleLine),
        .. (await TsGate.CheckAsync(reads, Svc.Git, Worktree, RunId, policy.Forbid, ct)).Select(RuleLine),
        .. (await NamespaceGate.CheckAsync(reads, policy.ForbidNamespaces)).Select(RuleLine),
        .. (await QualityGate.AssertionsAsync(Svc.Git, Worktree, RunId, ct)).Select(AssertionLine),
    ];

    private static string AssertionLine(AssertionDrop d) =>
        $"- {d.File}: {d.After} assertions, {d.Before} on the integration branch; tests must not get weaker (restore them, or add ones that check the new behaviour)";

    private static string RuleLine(RuleViolation v) => $"- {v.Edge.Source} references {v.Edge.Target}: forbidden by the repo's rules ({v.Rule.Why})";

    private static string QualityLine(QualityViolation v) => $"- {v.Function.File}:{v.Function.Line} {v.Function.Name}: {v.Measure} {v.Value:0.#} "
        + (v.Baseline is { } b ? $"(was {b:0.#}; touched code must not get worse)" : $"(limit {v.Limit:0.#} for new code)");

    /// The file-size limit to tell the agent, or null when the rule is off.
    private int? FileLimit => Svc.Settings.Verify.FileSizeRule is { Mode: not QualityMode.Off } r ? r.MaxLines : null;

    /// Files in the writable paths already near or over the limit, for the brief; refreshed before each turn's brief.
    private IReadOnlyList<string>? _nearLimit;

    private async Task RefreshNearLimitAsync(IEnumerable<PathPattern> writable, CancellationToken ct)
    {
        await EnsureLegacyDebtAsync(ct);
        _nearLimit = null;
        if (FileLimit is not { } limit) return;
        var generated = (_generated ??= CodegenPhase.GeneratedFiles(Svc.Settings.Workspace.RunDir(RunId))).Select(f => f.Path).ToList();
        var area = writable.ToList();
        var sizes = new List<Tuple<string, int>>();
        foreach (var path in (await Svc.Git.RepoFilesAsync(Worktree, ct)).Where(p => FileSizeModule.isMeasured(ListModule.OfSeq(generated), p) && InScope(p, area)).Take(5000))
        {
            var full = Path.Combine(Worktree, path);
            if (File.Exists(full)) sizes.Add(Tuple.Create(path, FileSizeModule.countLines(await File.ReadAllTextAsync(full, ct))));
        }
        var lines = FileSizeModule.nearLimit(limit, ListModule.OfSeq(sizes)).ToList();
        _nearLimit = lines.Count == 0 ? null : lines;
    }

    private async Task<IReadOnlyList<FileSizeViolation>> FileSizeViolationsAsync(CancellationToken ct) =>
        await FileSizeGate.EvaluateAsync(Svc.Git, Worktree, RunId, Svc.Settings.Verify.FileSizeRule.MaxLines,
            (_generated ??= CodegenPhase.GeneratedFiles(Svc.Settings.Workspace.RunDir(RunId))).Select(f => f.Path).ToList(), ct);

    private async Task<List<string>> FileSizeLinesAsync(IReadOnlyList<PathPattern> writable, CancellationToken ct) =>
        (await FileSizeViolationsAsync(ct)).Select(v => FileSizeModule.message(FileSizeGate.CanSplitBeside(v.File.Path, writable), v)).ToList();

    /// The file-size ratchet over the files the task wrote, against the integration branch. Block mode returns a failing outcome
    /// that joins the green ones (so it is refused and reaches the next brief); report mode only writes the ledger row.
    private async Task<VerifyOutcome?> FileSizeOutcomeAsync(int attempt, IReadOnlyList<PathPattern> writable, CancellationToken ct, IEnumerable<PathPattern>? testWrites = null)
    {
        await DepthReportAsync(attempt, testWrites ?? [], ct); // report-only, so it never joins the outcomes: it rides this stage to keep TeamRunner.cs from growing
        var rule = Svc.Settings.Verify.FileSizeRule;
        if (rule.Mode == QualityMode.Off) return null;
        var started = DateTime.UtcNow;
        var found = await FileSizeViolationsAsync(ct);
        if (found.Count == 0)
        {
            if (rule.Mode == QualityMode.Report) await Svc.LogAsync(RunId, "file_size", LedgerKinds.Verify, "clean", JsonSerializer.Serialize(new { attempt }), _teamId, _taskId, ct);
            return null;
        }
        var block = rule.Mode == QualityMode.Block;
        await Svc.LogAsync(RunId, "file_size", LedgerKinds.Verify, block ? "blocked" : "reported",
            JsonSerializer.Serialize(new { attempt, limit = rule.MaxLines, violations = found.Select(v => new { file = v.File.Path, lines = v.File.Lines, @base = v.File.Base?.Value, kind = v.Kind.ToString() }) }), _teamId, _taskId, ct);
        return block ? new VerifyOutcome("file_size", 1, (long)(DateTime.UtcNow - started).TotalMilliseconds, FileSizeGate.Text(found, writable)) : null;
    }

    /// The module-depth report over the C# files the task wrote: pass-through functions and shallow files, against the integration
    /// branch. Report only: it writes one ledger row (the PR's quality section reads it) and never blocks. `violations` are new, `debt` was already there.
    private async Task DepthReportAsync(int attempt, IEnumerable<PathPattern> testWrites, CancellationToken ct)
    {
        var policy = Svc.Settings.Verify.QualityPolicy;
        if ((policy?.DepthMode ?? QualityMode.Report) == QualityMode.Off) return;
        var (found, error) = await DepthGate.TryEvaluateAsync(Svc.Git, Worktree, RunId, policy?.DepthLimits ?? Depth.defaults, testWrites.ToList(),
            (_generated ??= CodegenPhase.GeneratedFiles(Svc.Settings.Workspace.RunDir(RunId))).Select(f => f.Path).ToList(), ct);
        if (found is null)
        {
            await Svc.LogAsync(RunId, "depth", LedgerKinds.Verify, "error", JsonSerializer.Serialize(new { attempt, error }), _teamId, _taskId, ct); // advisory: carry on with the other gates
            return;
        }
        await Svc.LogAsync(RunId, "depth", LedgerKinds.Verify, found.New.IsEmpty ? "clean" : "reported",
            JsonSerializer.Serialize(new { attempt, violations = found.New.Select(Depth.message), debt = found.Debt.Select(Depth.message) }), _teamId, _taskId, ct);
    }
}
