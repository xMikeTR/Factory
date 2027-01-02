using Factory.S2.Quality;
using Microsoft.FSharp.Collections;
using Microsoft.FSharp.Core;
using System.Text.Json;
using Factory.Core;
using Factory.Harness;
using Factory.Harness.Registry;
using Factory.Harness.Routing;
using Factory.Harness.Spending;
using Factory.Harness.Policy;
using Factory.Harness.Sandbox;
using Factory.S2.Git;
using Factory.S2.Teams;
using Factory.S2.Verify;

namespace Factory.S2;

using Core = Factory.Core.Core; // "Core" alone binds to the namespace Factory.Core from inside Factory.*

public sealed record FactorySettings(
    string RepoPath,
    string RegistryPath,
    string BaseBranch,
    string StateDir,
    int MaxPlannerAttempts,
    Limits TaskLimits,
    IReadOnlyList<string> CommandAllowList,
    /// Full suite. Also the P2P baseline/regression check when it writes JUnit XML to
    /// $FACTORY_TEST_RESULTS (relative to the worktree); with no results the check is off. The repo's
    /// `integration.testCommand` in .factory/policy.yaml wins over FACTORY_INTEGRATION_TEST_CMD; null is
    /// discovered from the worktree each time (SuiteDiscovery).
    string? IntegrationTestCommand,
    string? PObserveCommand,
    /// From the target repo's .factory/policy.yaml; null is the default (auto).
    MergePolicy? MergePolicy = null,
    /// From the same file's `quality:` section; null is off (no measuring).
    QualityPolicy? QualityPolicy = null,
    /// From the same file's `npm:` section.
    NpmPolicy? Npm = null,
    /// From the same file's `verify:` section: the repo's one verify (and parity) script; null is none.
    VerifyConvention? Verify = null,
    /// .factory/ui-contract.yaml: the UI items a human says must keep working (used when `quality.ui` is on).
    IReadOnlyList<UiItem>? UiContract = null,
    /// Runs the frozen acceptance specs in integration verify (when the handover has any); writes
    /// Playwright's JSON report to $PLAYWRIGHT_JSON_OUTPUT_NAME. The gate has no model in the loop.
    string AcceptanceCommand = "npx playwright test --reporter=json",
    /// Runs the generated page tests (`ui-contract/tests/*.page.test.tsx`) in integration verify, in the runner image; Vitest's
    /// JSON reporter must write its report (it prints its path); the default reporter prints each failure with its diff and step timeline, the HTML reporter writes `.vitest/`. FACTORY_UI_CMD.
    string UiCommand = UiPageCheck.DefaultCommand,
    /// Raw-value ban over generated UI (stylelint writing JSON to $FACTORY_LINT_REPORT). Runs in integration
    /// verify only when the handover froze design tokens; null is off.
    string? TokenLintCommand = null,
    /// Give the implementer `playwright_cli` to poke its own UI before the gate (on unless FACTORY_PLAYWRIGHT_CLI=0; the runner
    /// image carries @playwright/cli and the task's dev server must be reachable on localhost). Turn it off to run the
    /// no-browser arm of `compare-browser`.
    bool PlaywrightCli = false,
    /// Renders each element in each state and breakpoint and writes PNGs to $FACTORY_SCREENSHOT_DIR for one human
    /// review at freeze (FACTORY_SCREENSHOT_CMD); null is off. Never a gate.
    string? ScreenshotCommand = null,
    /// Where the integration tests leave their logs, relative to the worktree, for `pobserve-check` (FACTORY_POBSERVE_LOGS).
    string PObserveLogs = "artifacts/test-logs",
    /// Read-only references by handover key, each bound to an absolute folder outside the repo by `--reference key=path`
    /// (validated against the handover before a run starts); null or empty is none.
    IReadOnlyDictionary<string, string>? References = null,
    /// `--repo Api=../api --repo Ui=../ui`: repo name to full path. Null or empty is the single-repo form (RepoPath only).
    IReadOnlyDictionary<string, string>? Repos = null,
    /// From the primary repo's `contract:` section: the breaking-change and client-compile commands of a split project.
    ContractConvention? Contract = null,
    /// Runs the generated holdout test (`ui-contract/tests/*.holdout.test.tsx`) in a scratch copy of the integration branch; Vitest's JSON
    /// reporter must write its report. The comparison is ARIA only, so no runner image is needed. FACTORY_UI_HOLDOUT_CMD.
    string UiHoldoutCommand = "npx vitest run --project ui-holdout --reporter=json",
    /// How many times one holdout (screen, or screen and criterion) may fail on one work item before a person decides. FACTORY_HOLDOUT_RETRIES.
    int HoldoutRetries = 2,
    /// Most UI mutants tried per screen (FACTORY_UI_MUTANTS_MAX); the rest are cut in generate order and the cut is logged.
    int UiMutantsMax = 40,
    /// designc's app folder (scripts/designc-core.js), which generates the acceptance holdout specs. FACTORY_DESIGNC_DIR; null is none.
    string? DesigncDir = null,
    /// FACTORY_CODEGEN=on|off (default on): the codegen phase before the planner. Off logs `off` and skips the phase and its seeding.
    bool CodegenOn = true,
    /// The primary repo's `codegen: { csharp: [...] }` policy; null is the default (see Codegen.targets).
    IReadOnlyList<string>? CodegenCsharp = null,
    /// `codegen: { typescript: [...] }`; null is the default (repos that call an operation and have a package.json on the base branch).
    IReadOnlyList<string>? CodegenTypescript = null,
    /// `codegen: { handWritten: off|report|block }`: how the `generated_boundary` stage treats hand-written clients and DTOs. Default report.
    QualityMode CodegenHandWritten = QualityMode.Report,
    /// `codegen: { events: { types: { id: Guid } } }`: pack type to CLR type for generated event contracts; null is the default table.
    FSharpMap<string, string>? CodegenEventTypes = null,
    /// `codegen: { skeletons: on }`: a gap file per handler the design fixes (default off: nothing changes).
    bool CodegenSkeletons = false,
    /// The file-size ratchet (block, 1000 lines unless set); see FileSizePolicy.
    FileSizePolicy? FileSize = null,
    /// A change run's registry checked out (detached) at the approved commit, under the run folder; null for a single-item handover.
    /// Frozen inputs (P models, UI specs) are read from it; the registry's ledger and decisions stay in RegistryPath.
    string? ApprovedRegistry = null)
{
    /// The file-size ratchet in force (the default when none was resolved, as in tests that build settings by hand).
    public FileSizePolicy FileSizeRule => FileSize ?? FileSizePolicy.Default;

    /// Where frozen design files are read from: the approved commit's worktree for a change run, else the registry folder.
    public string RegistryRead => ApprovedRegistry ?? RegistryPath;

    /// The names the plan validator checks task repos against; empty means unchecked (single repo).
    public string[] RepoNames => Repos is null ? [] : [.. Repos.Keys];

    public static FactorySettings FromEnvironment(string repo, string? registry, string? baseBranch) => new(
        RepoPath: Path.GetFullPath(repo),
        RegistryPath: Path.GetFullPath(registry ?? Env("FACTORY_REGISTRY", Path.Combine(repo, "..", "registry"))),
        BaseBranch: baseBranch ?? Env("FACTORY_BASE_BRANCH", "main"),
        StateDir: Path.GetFullPath(Env("FACTORY_STATE_DIR", Path.Combine(repo, ".factory"))),
        MaxPlannerAttempts: int.Parse(Env("FACTORY_MAX_PLANNER_ATTEMPTS", "3")),
        TaskLimits: new Limits(                                     // (MaxTurns, MaxVerifyAttempts)
            int.Parse(Env("FACTORY_MAX_TURNS", "8")),
            int.Parse(Env("FACTORY_MAX_VERIFY_ATTEMPTS", "3"))),
        CommandAllowList: CommandList.Split(Env(CommandList.Name, CommandList.DotnetDefault)),
        IntegrationTestCommand: IntegrationPolicyFile.TestCommand(Path.GetFullPath(repo)) ?? Environment.GetEnvironmentVariable("FACTORY_INTEGRATION_TEST_CMD"),
        PObserveCommand: Environment.GetEnvironmentVariable("FACTORY_POBSERVE_CMD"),
        MergePolicy: MergePolicyFile.FromEnvironment(Path.GetFullPath(repo)),
        QualityPolicy: QualityPolicyFile.Load(Path.GetFullPath(repo)),
        Verify: VerifyPolicyFile.Load(Path.GetFullPath(repo)),
        Contract: ContractPolicyFile.Load(Path.GetFullPath(repo)),
        Npm: NpmPolicyFile.Load(Path.GetFullPath(repo)),
        UiContract: UiContractFile.Load(Path.GetFullPath(repo)),
        AcceptanceCommand: Env("FACTORY_ACCEPTANCE_CMD", "npx playwright test --reporter=json"),
        UiCommand: Env("FACTORY_UI_CMD", UiPageCheck.DefaultCommand),
        UiHoldoutCommand: Env("FACTORY_UI_HOLDOUT_CMD", "npx vitest run --project ui-holdout --reporter=json"),
        UiMutantsMax: int.TryParse(Environment.GetEnvironmentVariable("FACTORY_UI_MUTANTS_MAX"), out var uiMax) && uiMax > 0 ? uiMax : 40,
        HoldoutRetries: int.TryParse(Environment.GetEnvironmentVariable("FACTORY_HOLDOUT_RETRIES"), out var retries) && retries >= 0 ? retries : 2,
        DesigncDir: Environment.GetEnvironmentVariable("FACTORY_DESIGNC_DIR") is { Length: > 0 } designc ? designc : null,
        CodegenOn: !string.Equals(Environment.GetEnvironmentVariable("FACTORY_CODEGEN"), "off", StringComparison.OrdinalIgnoreCase),
        CodegenCsharp: CodegenPolicyFile.Load(Path.GetFullPath(repo)).Csharp,
        CodegenTypescript: CodegenPolicyFile.Load(Path.GetFullPath(repo)).Typescript,
        CodegenHandWritten: CodegenPolicyFile.Load(Path.GetFullPath(repo)).HandWritten,
        CodegenEventTypes: CodegenPolicyFile.Load(Path.GetFullPath(repo)).EventTypes,
        CodegenSkeletons: CodegenPolicyFile.Load(Path.GetFullPath(repo)).Skeletons,
        FileSize: FileSizePolicy.Resolve(QualityPolicyFile.Load(Path.GetFullPath(repo)), Environment.GetEnvironmentVariable(FileSizePolicy.ModeVariable), Environment.GetEnvironmentVariable(FileSizePolicy.LinesVariable)),
        TokenLintCommand: Environment.GetEnvironmentVariable("FACTORY_TOKEN_LINT_CMD"),
        PlaywrightCli: Environment.GetEnvironmentVariable("FACTORY_PLAYWRIGHT_CLI") != "0",
        ScreenshotCommand: Environment.GetEnvironmentVariable("FACTORY_SCREENSHOT_CMD"),
        PObserveLogs: Env("FACTORY_POBSERVE_LOGS", Factory.S2.Verify.PObserveRun.DefaultLogs));

    /// Which browser tool the implementer had, for the CLI-vs-MCP comparison: FACTORY_BROWSER_TOOL (cli | mcp), else cli when
    /// the CLI self-check is on, else none. Logged with every acting turn.
    public string BrowserVariant => Environment.GetEnvironmentVariable("FACTORY_BROWSER_TOOL") ?? (PlaywrightCli ? "cli" : "none");

    public string RunDir(string runId) => Path.Combine(StateDir, "runs", runId);
    /// The repo map (name -> path) of a split run, written by `run` so `close` knows every repo without being told again.
    public string ReposPath(string runId) => Path.Combine(RunDir(runId), "repos.json");
    public string PlanPath(string runId) => Path.Combine(RunDir(runId), "plan.json");
    public string DispatchPath(string runId) => Path.Combine(RunDir(runId), "dispatch.json");
    public string HandoverCopyPath(string runId) => Path.Combine(RunDir(runId), "handover.json");
    /// Regeneration: the previous run's id, then (once the plan is accepted) which tasks re-run.
    public string SincePath(string runId) => Path.Combine(RunDir(runId), "since");
    public string RegenerationPath(string runId) => Path.Combine(RunDir(runId), "regeneration.json");
    /// Repair: which failed run this one repairs, and the failures each re-run task must fix.
    public string RepairPath(string runId) => Path.Combine(RunDir(runId), "repair.json");

    private static string Env(string name, string fallback) => Environment.GetEnvironmentVariable(name) ?? fallback;
}

/// Everything the executors share. Executors stay thin: they move messages and call these.
public sealed class FactoryServices(
    FactorySettings settings,
    ILedger ledger,
    FactoryAgents agents,
    IConfigurator configurator,
    GitWorkspace git,
    VerifyRunner verify,
    ISandboxFactory sandboxes,
    IPullRequests pullRequests,
    IReviewer reviewer,
    IMutationRunner? mutation = null,
    IQaRunner? qa = null,
    IContextSource? context = null,
    bool injectContext = false,
    RoutingSetup? routing = null,
    IReadOnlyDictionary<string, GitWorkspace>? repoGits = null,
    IReadOnlyDictionary<string, IPullRequests>? repoPullRequests = null,
    ICodeGenerator? codegen = null) : IDisposable
{
    public FactorySettings Settings { get; } = settings;

    /// Releases what the wiring built and these services own: the ledger, every workspace and the sandbox factory (with its heavy gate).
    /// Dispose the services a command got from ServiceWiring.Services, not the copies ForRepo returns (they share these).
    public void Dispose()
    {
        (Ledger as IDisposable)?.Dispose();
        foreach (var g in RepoGits.Values.Append(Git).Distinct()) g.Dispose();
        (Sandboxes as IDisposable)?.Dispose();
    }

    /// The PR host bound to the registry repo, for a change run: its registry PR completes after the code PR (PairedMerge). Null on a dry run.
    public IApprovalComments? RegistryHost { get; set; }
    /// One workspace per named repo (`--repo Api=.. --repo Ui=..`); empty for a single-repo run, where `Git` is the only one.
    public IReadOnlyDictionary<string, GitWorkspace> RepoGits { get; } = repoGits ?? new Dictionary<string, GitWorkspace>();

    /// These services with `Git` swapped for the repo's workspace, so a team's runner works in its own repo without
    /// every call site naming one. A null or unnamed repo (single-repo run) is these services as they are.
    public FactoryServices ForRepo(string? repo)
    {
        if (repo is null || !RepoGits.TryGetValue(repo, out var git)) return this;
        var copy = (FactoryServices)MemberwiseClone();
        copy.Git = git;
        return copy;
    }
    public ILedger Ledger { get; } = ledger;
    public FactoryAgents Agents { get; } = agents;
    public IConfigurator Configurator { get; } = configurator;
    public GitWorkspace Git { get; private set; } = git;
    public VerifyRunner Verify { get; } = verify;
    /// Where agent commands run during a turn (verify uses its own); never the host environment.
    public ISandboxFactory Sandboxes { get; } = sandboxes;
    public IPullRequests PullRequests { get; } = pullRequests;
    /// The PR host bound to a named repo (a split run opens one PR per repo); the primary's host when the repo has none.
    public IPullRequests PullRequestsFor(string repo) =>
        repoPullRequests is not null && repoPullRequests.TryGetValue(repo, out var host) ? host : PullRequests;
    /// More than one named repo: the merge step opens a PR in each and the factory never merges.
    public bool IsSplit => RepoGits.Count > 1;
    /// Judges each task's green diff before it can pass; on the reviewer pool, apart from the implementer's.
    public IReviewer Reviewer { get; } = reviewer;
    /// Mutation tool seam; null means no tool is available (the mutation gate is skipped).
    public IMutationRunner? Mutation { get; } = mutation;
    /// Contract codegen seam; null means NSwag in the sandbox.
    public ICodeGenerator CodeGenerator { get; } = codegen ?? new SandboxCodeGenerator(sandboxes);
    /// QA seam; null means no QA environment (the QA gate is skipped).
    public IQaRunner? Qa { get; } = qa;
    /// Where a task's context bundle comes from (FACTORY_CONTEXT_SOURCE); none unless chosen. A miss never stops a run.
    /// FACTORY_CONTEXT_INJECT=1: a fetched bundle is also put into the agent's brief (off: it is only recorded).
    public bool InjectContext { get; } = injectContext;
    public IContextSource Context { get; } = context ?? new NoContextSource();

    /// Handover and plan are re-read and re-validated from disk at each step rather than carried
    /// in messages: messages stay small and serialisable for checkpoints, and a resumed run
    /// re-checks its inputs instead of trusting them.
    public Handover LoadHandover(string runId) =>
        UiContractSeed.WithLayoutPlaces(UiContractSeed.WithMachineFiles(Core.ParseHandover(File.ReadAllText(Settings.HandoverCopyPath(runId))), Settings.RunDir(runId)), Settings.RunDir(runId));

    /// The bound pages whose approved placements are not in the repo today (page file -> missing ids). Read here, at the edge;
    /// the plan check in Factory.Core takes the result as input.
    public async Task<IReadOnlyDictionary<string, string[]>> PagesMissingPlacementsAsync(Handover handover, string runId, CancellationToken ct)
    {
        var missing = new Dictionary<string, string[]>();
        var there = new Dictionary<GitWorkspace, HashSet<string>>();
        foreach (var s in UiOverlay.pages(handover.Ui))
        {
            var ids = await PlacementIdsAsync(PageGit(handover, s.File), runId, there, ct);
            var absent = UiCodeCheck.placementIds(s.Spec.Text).Where(id => !ids.Contains(id)).ToArray();
            if (absent.Length > 0) missing[s.File] = absent;
        }
        return missing;
    }

    /// The popup files of this run (their decided `Layout.Place`, one per file) that the plan has to build: the file is not on the base
    /// branch, or the popups' approved placements are not all in the repo, or a popup moves out of another file. A built file is left to
    /// the planner. Popups without a decided place (an older handover, layout "own") are not listed. Read here, at the edge.
    public async Task<IReadOnlyList<PopupFile>> PopupFilesToBuildAsync(Handover handover, string runId, CancellationToken ct)
    {
        var result = new List<PopupFile>();
        var there = new Dictionary<GitWorkspace, HashSet<string>>();
        var placed = handover.Ui.Where(s => s.Layout is { Value.Place: { } }).GroupBy(s => s.Layout!.Value.Place!.Value);
        foreach (var group in placed)
        {
            var file = group.Key;
            if (!PopupTasks.writable(handover, file)) continue; // no task could build it, so the planner is not told to
            var git = PageGit(handover, file);
            var ids = await PlacementIdsAsync(git, runId, there, ct);
            bool exists;
            await using (var baseline = await git.BaselineCheckoutAsync(runId, ct, Settings.BaseBranch))
                exists = File.Exists(Path.Combine(baseline.Path, file));
            var moved = group.Select(s => s.Layout!.Value.MovedFrom).FirstOrDefault(m => m is not null);
            var built = exists && group.All(s => UiCodeCheck.placementIds(s.Spec.Text).All(ids.Contains));
            if (built && moved is null) continue;
            var repo = RepoGits.FirstOrDefault(kv => kv.Value == git).Key;
            result.Add(new PopupFile(file, ListModule.OfSeq(group.Select(s => s.Screen)),
                ListModule.OfSeq(handover.Ui.Where(h => group.Any(s => h.Overlays.Contains(s.Screen))).Select(h => h.File).Distinct()),
                repo is null ? FSharpOption<string>.None : FSharpOption<string>.Some(repo), moved));
        }
        return result;
    }

    /// Decides where each popup with a planned layout goes (once; kept in the run folder), reading each popup against the base branch of the
    /// repo that owns its planned file, by the rule the page check uses. Each repo is checked out once. A run that kept a decision reads it.
    public async Task DecideLayoutsAsync(string runId, CancellationToken ct)
    {
        var handover = LoadHandover(runId);
        var runDir = Settings.RunDir(runId);
        if (!handover.Ui.Any(s => s.Layout is not null)) return;
        if (File.Exists(Path.Combine(runDir, "ui-layout.json"))) { UiContractSeed.DecideLayouts(handover, runDir, ""); return; }
        var open = new Dictionary<GitWorkspace, (IAsyncDisposable Hold, string Path)>();
        try
        {
            foreach (var file in handover.Ui.Where(s => s.Layout is not null).Select(s => s.Layout!.Value.File).Distinct())
            {
                var git = PageGit(handover, file);
                if (open.ContainsKey(git)) continue;
                var baseline = await git.BaselineCheckoutAsync(runId, ct, Settings.BaseBranch);
                open[git] = (baseline, baseline.Path);
            }
            UiContractSeed.DecideLayouts(handover, runDir, f => open[PageGit(handover, f)].Path);
        }
        finally { foreach (var (hold, _) in open.Values) await hold.DisposeAsync(); }
    }

    /// Every placement id in the base branch of one repo, one scan per repo: every UI file, as the task gate reads its baseline, so placements in child components count.
    private async Task<HashSet<string>> PlacementIdsAsync(GitWorkspace git, string runId, Dictionary<GitWorkspace, HashSet<string>> there, CancellationToken ct)
    {
        if (there.TryGetValue(git, out var known)) return known;
        var (globs, testGlobs) = Quality.UiGate.Globs(Settings.QualityPolicy?.Ui);
        await using var baseline = await git.BaselineCheckoutAsync(runId, ct, Settings.BaseBranch);
        var ids = Quality.UiInventory.Scan(baseline.Path, globs, testGlobs)
            .Where(i => i.Kind.Tag == UiItemKind.Tags.PlacementId).Select(i => i.Id).ToHashSet();
        there[git] = ids;
        return ids;
    }

    /// Existing files at or near the file-size limit, for the plan check (null when the rule does not block).
    public async Task<IReadOnlyDictionary<string, int>?> NearLimitFilesAsync(string runId, CancellationToken ct) =>
        Settings.FileSizeRule.Mode == QualityMode.Block
            ? await Quality.FileSizeGate.NearLimitAsync(RepoGits.Values.Append(Git), runId, Settings.BaseBranch, Settings.FileSizeRule.MaxLines, ct)
            : null;

    /// The workspace a page file lives in: the repo of the element whose code areas cover it, else the repo named Ui (where the
    /// integrated page check reads it), else the primary repo.
    internal GitWorkspace PageGit(Handover handover, string file) =>
        (AllowedEdges.owner(handover.Elements, Microsoft.FSharp.Core.FSharpOption<string>.None, file)?.Value.Repo?.Value is { } r && RepoGits.TryGetValue(r, out var owned) ? owned : null)
        ?? RepoGits.GetValueOrDefault("Ui") ?? Git;

    /// Re-reads the stored plan at every step, so it does not apply the page rule: that is checked once, when the plan is made (the base
    /// branch lacks the half-built work of a resumed run, and a resumed run must not be refused for it).
    public ValidatedPlan LoadValidatedPlan(string runId)
    {
        var validation = Core.ValidatePlan(LoadHandover(runId), File.ReadAllText(Settings.PlanPath(runId)), Settings.RepoNames);
        return validation.IsValid
            ? validation.Plan
            : throw new FactoryRejectedException("stored plan no longer validates", validation.Errors);
    }

    public DispatchPlan LoadDispatch(string runId) => Core.Dispatch(LoadValidatedPlan(runId));

    /// The task ids a regeneration run re-runs; null when every task runs (not a regeneration).
    public IReadOnlySet<string>? LoadRerun(string runId) =>
        File.Exists(Settings.RegenerationPath(runId))
            ? JsonSerializer.Deserialize<RegenerationFile>(File.ReadAllText(Settings.RegenerationPath(runId)))!.Rerun.ToHashSet()
            : null;

    /// Catalog routing (FACTORY_ROUTING=catalog); null means every model comes from the FACTORY_MODEL_* variables.
    public RoutingSetup? Routing { get; } = routing;

    private string? _routedRun;

    /// Routes every (task, role) pair of the run once, hands the ladders to the agents, and (when `logRows`) writes one
    /// `route` ledger row per pair. Throws FactoryRejectedException, listing the reasons, when a pair has no eligible
    /// model; nothing is written then. A no-op when routing is off. The seed is stable, so a resumed run (a new
    /// process) routes the same ladders again: it calls this with `logRows: false`.
    public async ValueTask RouteAsync(string runId, Handover handover, IEnumerable<PlannedTask> tasks, bool logRows, CancellationToken ct)
    {
        if (Routing is not { } routing) return;
        // What the ledgers have shown so far; once routed, the route rows pin the ladders for this run (see EnsureRoutedAsync).
        var known = routing.Catalog.Select(m => m.Id).ToHashSet();
        var now = DateTimeOffset.UtcNow;
        var stats = await LearningReader.StatsAsync(Settings.StateDir, known.Contains, routing.Config.Learning, now, ct, Settings.RegistryPath);
        // Phase 4: imported prices replace the catalog's placeholders; the item's and the user's spend set the budget state.
        var (catalog, _) = BudgetStore.ApplyPrices(routing.Catalog, Prices, DateOnly.FromDateTime(now.UtcDateTime));
        var (budget, budgetWarnings) = await BudgetStateReader.ReadAsync(Settings.StateDir, Ledger, CostBudgetPolicyFile.Load(Settings.RepoPath),
            handover.WorkItem is { } wi ? wi.Value : null, now, ct);
        foreach (var w in budgetWarnings) Console.Error.WriteLine("budget: " + w);
        var table = RunRouter.Route(runId, handover, tasks, catalog, routing.Config, stats: stats, budget: budget);
        Agents.UseRouting(table, routing.ClientFor);
        _routedRun = runId;
        if (!logRows) return;
        var taskList = tasks.ToList();
        foreach (var row in table.Rows)
            await LogAsync(runId, "route", LedgerKinds.Route,
                payload: JsonSerializer.Serialize(new { role = row.Role, size = row.Size, repo = RepoOfTask(handover, taskList, row.TaskId), risk = row.Risk, ladder = row.Ladder, warnings = row.Warnings, canary = row.Canary }),
                taskId: row.TaskId, ct: ct);
    }

    /// Imported prices (phase 4), read once per process; empty when nothing was imported, so no cost is recorded.
    private IReadOnlyList<PriceRow>? _prices;
    public IReadOnlyList<PriceRow> Prices => _prices ??= BudgetStore.LoadPrices(Settings.StateDir);

    /// The cost of a turn (the model id's catalog model name is what the import prices) at the price in force today; null when the model has no imported price (the row stays cost-less).
    public decimal? CostOf(string? modelId, Microsoft.Extensions.AI.UsageDetails? usage) =>
        modelId is null || usage is null ? null
            : BudgetStore.CostOf(Prices, Routing?.Catalog.FirstOrDefault(m => m.Id == modelId)?.ModelName ?? modelId,
                usage.InputTokenCount ?? 0, usage.OutputTokenCount ?? 0, DateOnly.FromDateTime(DateTime.UtcNow));

    /// The repo a task works in (its elements' single repo, as `ValidatedPlan.RepoOf`); null when none, so the row omits nothing it knows.
    private static string? RepoOfTask(Handover handover, List<PlannedTask> tasks, string taskId)
    {
        var task = tasks.FirstOrDefault(t => t.Id.Value == taskId);
        if (task is null) return null;
        var repos = handover.Elements.Where(e => task.Elements.Contains(e.Id)).Select(e => e.Repo).Where(r => r is not null)
            .Select(r => r!.Value).Distinct().ToList();
        return repos.Count == 1 ? repos[0] : null;
    }

    /// Makes sure this process has the run's ladders (first thing of a wave, so a resumed run is routed). A run that
    /// already wrote `route` rows keeps exactly those ladders: learned stats move between processes, the run's
    /// ladders must not. A run with none (or naming a model the catalog dropped) is routed afresh and logged.
    public async ValueTask EnsureRoutedAsync(string runId, CancellationToken ct)
    {
        if (Routing is not { } routing || _routedRun == runId) return;
        var recorded = new List<LedgerEvent>();
        await foreach (var e in Ledger.ReadAsync(runId, ct))
            if (e.Kind == LedgerKinds.Route) recorded.Add(e);
        if (RunRouter.Rebuild(recorded, routing.Catalog) is { } table)
        {
            Agents.UseRouting(table, routing.ClientFor);
            _routedRun = runId;
            return;
        }
        await RouteAsync(runId, LoadHandover(runId), LoadValidatedPlan(runId).Plan.Tasks, logRows: true, ct);
    }

    /// The run entered a stage: Build's Runs shows the latest. `index` of `total` counts steps inside the stage (task 3 of 7).
    public ValueTask StageAsync(string runId, string stage, string? detail = null, int? index = null, int? total = null, CancellationToken ct = default) =>
        LogAsync(runId, "stage", LedgerKinds.RunStage, outcome: stage,
            payload: JsonSerializer.Serialize(new { detail, index, total }, new JsonSerializerOptions { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull }), ct: ct);

    public ValueTask LogAsync(string runId, string stage, string kind, string? outcome = null, string? payload = null,
        string? teamId = null, string? taskId = null, CancellationToken ct = default) =>
        Ledger.AppendAsync(new LedgerEvent(runId, "S2", stage, kind, TaskId: taskId, TeamId: teamId, Outcome: outcome, Payload: payload), ct);
}

/// regeneration.json. `Reasons` says why each task re-runs; a file without it (an earlier Factory's) still loads, with none.
public sealed record RegenerationFile(string Since, string[] Changed, string[] Rerun, RerunReasonFile[]? Reasons = null);

public sealed record RerunReasonFile(
    [property: System.Text.Json.Serialization.JsonPropertyName("input")] string Input,
    [property: System.Text.Json.Serialization.JsonPropertyName("id")] string Id,
    [property: System.Text.Json.Serialization.JsonPropertyName("tasks")] string[] Tasks);
