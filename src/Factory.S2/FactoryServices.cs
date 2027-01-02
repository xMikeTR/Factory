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

/// The settings of one run, grouped by the module that owns them: `settings.Verify.AcceptanceCommand`, `settings.Workspace.RunDir(id)`.
public sealed record FactorySettings(
    WorkspaceSettings Workspace,
    TaskSettings Tasks,
    VerifySettings Verify,
    UiSettings Ui,
    CodegenSettings Codegen,
    MergeSettings Merge)
{
    public static FactorySettings FromEnvironment(string repo, string? registry, string? baseBranch)
    {
        var full = Path.GetFullPath(repo);
        var quality = QualityPolicyFile.Load(full);
        var codegen = CodegenPolicyFile.Load(full);
        return new(
            Workspace: new WorkspaceSettings(
                RepoPath: full,
                RegistryPath: Path.GetFullPath(registry ?? Env("FACTORY_REGISTRY", Path.Combine(repo, "..", "registry"))),
                BaseBranch: baseBranch ?? Env("FACTORY_BASE_BRANCH", "main"),
                StateDir: Path.GetFullPath(Env("FACTORY_STATE_DIR", Path.Combine(repo, ".factory"))),
                DesigncDir: Environment.GetEnvironmentVariable("FACTORY_DESIGNC_DIR") is { Length: > 0 } designc ? designc : null),
            Tasks: new TaskSettings(
                TaskLimits: new Limits(                                     // (MaxTurns, MaxVerifyAttempts)
                    int.Parse(Env("FACTORY_MAX_TURNS", "8")),
                    int.Parse(Env("FACTORY_MAX_VERIFY_ATTEMPTS", "3"))),
                CommandAllowList: CommandList.Split(Env(CommandList.Name, CommandList.DotnetDefault)),
                MaxPlannerAttempts: int.Parse(Env("FACTORY_MAX_PLANNER_ATTEMPTS", "3")),
                PlaywrightCli: Environment.GetEnvironmentVariable("FACTORY_PLAYWRIGHT_CLI") != "0"),
            Verify: new VerifySettings(
                IntegrationTestCommand: IntegrationPolicyFile.TestCommand(full) ?? Environment.GetEnvironmentVariable("FACTORY_INTEGRATION_TEST_CMD"),
                PObserveCommand: Environment.GetEnvironmentVariable("FACTORY_POBSERVE_CMD"),
                PObserveLogs: Env("FACTORY_POBSERVE_LOGS", Factory.S2.Verify.PObserveRun.DefaultLogs),
                QualityPolicy: quality,
                Npm: NpmPolicyFile.Load(full),
                Convention: VerifyPolicyFile.Load(full),
                Contract: ContractPolicyFile.Load(full),
                AcceptanceCommand: Env("FACTORY_ACCEPTANCE_CMD", "npx playwright test --reporter=json"),
                FileSize: FileSizePolicy.Resolve(quality, Environment.GetEnvironmentVariable(FileSizePolicy.ModeVariable), Environment.GetEnvironmentVariable(FileSizePolicy.LinesVariable))),
            Ui: new UiSettings(
                UiContract: UiContractFile.Load(full),
                UiCommand: Env("FACTORY_UI_CMD", UiPageCheck.DefaultCommand),
                TokenLintCommand: Environment.GetEnvironmentVariable("FACTORY_TOKEN_LINT_CMD"),
                ScreenshotCommand: Environment.GetEnvironmentVariable("FACTORY_SCREENSHOT_CMD"),
                UiHoldoutCommand: Env("FACTORY_UI_HOLDOUT_CMD", "npx vitest run --project ui-holdout --reporter=json"),
                HoldoutRetries: int.TryParse(Environment.GetEnvironmentVariable("FACTORY_HOLDOUT_RETRIES"), out var retries) && retries >= 0 ? retries : 2,
                UiMutantsMax: int.TryParse(Environment.GetEnvironmentVariable("FACTORY_UI_MUTANTS_MAX"), out var uiMax) && uiMax > 0 ? uiMax : 40),
            Codegen: new CodegenSettings(
                CodegenOn: !string.Equals(Environment.GetEnvironmentVariable("FACTORY_CODEGEN"), "off", StringComparison.OrdinalIgnoreCase),
                CodegenCsharp: codegen.Csharp,
                CodegenTypescript: codegen.Typescript,
                CodegenHandWritten: codegen.HandWritten,
                CodegenEventTypes: codegen.EventTypes,
                CodegenSkeletons: codegen.Skeletons),
            Merge: new MergeSettings(MergePolicyFile.FromEnvironment(full)));
    }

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
        copy._router = _router?.Copy(); // the copy keeps what this one knew so far (routed run, prices) and then goes its own way, as before the move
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

    /// Catalog routing (FACTORY_ROUTING=catalog); null means every model comes from the FACTORY_MODEL_* variables.
    public RoutingSetup? Routing { get; } = routing;

    private RunRouting? _router;
    /// Routes the run's (task, role) pairs and prices turns. Each copy ForRepo returns has its own, seeded from this one at the copy.
    public RunRouting Router => _router ??= new RunRouting(this);

    /// The run entered a stage: Build's Runs shows the latest. `index` of `total` counts steps inside the stage (task 3 of 7).
    public ValueTask StageAsync(string runId, string stage, string? detail = null, int? index = null, int? total = null, CancellationToken ct = default) =>
        LogAsync(runId, "stage", LedgerKinds.RunStage, outcome: stage,
            payload: JsonSerializer.Serialize(new { detail, index, total }, new JsonSerializerOptions { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull }), ct: ct);

    public ValueTask LogAsync(string runId, string stage, string kind, string? outcome = null, string? payload = null,
        string? teamId = null, string? taskId = null, CancellationToken ct = default) =>
        Ledger.LogAsync(runId, stage, kind, outcome, payload, teamId, taskId, ct);
}

public static class LedgerLogging
{
    /// One S2 ledger row; what `FactoryServices.LogAsync` wraps, so a module holding only the ledger can log the same way.
    public static ValueTask LogAsync(this ILedger ledger, string runId, string stage, string kind, string? outcome = null, string? payload = null,
        string? teamId = null, string? taskId = null, CancellationToken ct = default) =>
        ledger.AppendAsync(new LedgerEvent(runId, "S2", stage, kind, TaskId: taskId, TeamId: teamId, Outcome: outcome, Payload: payload), ct);
}

/// regeneration.json. `Reasons` says why each task re-runs; a file without it (an earlier Factory's) still loads, with none.
public sealed record RegenerationFile(string Since, string[] Changed, string[] Rerun, RerunReasonFile[]? Reasons = null);

public sealed record RerunReasonFile(
    [property: System.Text.Json.Serialization.JsonPropertyName("input")] string Input,
    [property: System.Text.Json.Serialization.JsonPropertyName("id")] string Id,
    [property: System.Text.Json.Serialization.JsonPropertyName("tasks")] string[] Tasks);
