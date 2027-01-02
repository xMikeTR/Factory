using Factory.Core;
using Factory.Harness.Policy;
using Factory.S2.Quality;
using Factory.S2.Verify;
using Microsoft.FSharp.Collections;

namespace Factory.S2;

/// The groups of FactorySettings, one per module that owns the settings in it, so a change to one area reads one small record.
public sealed record WorkspaceSettings(
    string RepoPath = "",
    string RegistryPath = "",
    string BaseBranch = "main",
    string StateDir = "",
    /// Read-only references by handover key, each bound to an absolute folder outside the repo by `--reference key=path`
    /// (validated against the handover before a run starts); null or empty is none.
    IReadOnlyDictionary<string, string>? References = null,
    /// `--repo Api=../api --repo Ui=../ui`: repo name to full path. Null or empty is the single-repo form (RepoPath only).
    IReadOnlyDictionary<string, string>? Repos = null,
    /// A change run's registry checked out (detached) at the approved commit, under the run folder; null for a single-item handover.
    /// Frozen inputs (P models, UI specs) are read from it; the registry's ledger and decisions stay in RegistryPath.
    string? ApprovedRegistry = null,
    /// designc's app folder (scripts/designc-core.js), which generates the acceptance holdout specs. FACTORY_DESIGNC_DIR; null is none.
    string? DesigncDir = null)
{
    /// Where frozen design files are read from: the approved commit's worktree for a change run, else the registry folder.
    public string RegistryRead => ApprovedRegistry ?? RegistryPath;

    /// The names the plan validator checks task repos against; empty means unchecked (single repo).
    public string[] RepoNames => Repos is null ? [] : [.. Repos.Keys];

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
}

public sealed record TaskSettings(
    Limits TaskLimits,
    IReadOnlyList<string> CommandAllowList,
    int MaxPlannerAttempts = 3,
    /// Give the implementer `playwright_cli` to poke its own UI before the gate (on unless FACTORY_PLAYWRIGHT_CLI=0; the runner
    /// image carries @playwright/cli and the task's dev server must be reachable on localhost). Turn it off to run the
    /// no-browser arm of `compare-browser`.
    bool PlaywrightCli = false)
{
    /// Which browser tool the implementer had, for the CLI-vs-MCP comparison: FACTORY_BROWSER_TOOL (cli | mcp), else cli when
    /// the CLI self-check is on, else none. Logged with every acting turn.
    public string BrowserVariant => Environment.GetEnvironmentVariable("FACTORY_BROWSER_TOOL") ?? (PlaywrightCli ? "cli" : "none");
}

public sealed record VerifySettings(
    /// Full suite. Also the P2P baseline/regression check when it writes JUnit XML to
    /// $FACTORY_TEST_RESULTS (relative to the worktree); with no results the check is off. The repo's
    /// `integration.testCommand` in .factory/policy.yaml wins over FACTORY_INTEGRATION_TEST_CMD; null is
    /// discovered from the worktree each time (SuiteDiscovery).
    string? IntegrationTestCommand = null,
    string? PObserveCommand = null,
    /// Where the integration tests leave their logs, relative to the worktree, for `pobserve-check` (FACTORY_POBSERVE_LOGS).
    string PObserveLogs = "artifacts/test-logs",
    /// From the same file's `quality:` section; null is off (no measuring).
    QualityPolicy? QualityPolicy = null,
    /// From the same file's `npm:` section.
    NpmPolicy? Npm = null,
    /// From the same file's `verify:` section: the repo's one verify (and parity) script; null is none.
    VerifyConvention? Convention = null,
    /// From the primary repo's `contract:` section: the breaking-change and client-compile commands of a split project.
    ContractConvention? Contract = null,
    /// Runs the frozen acceptance specs in integration verify (when the handover has any); writes
    /// Playwright's JSON report to $PLAYWRIGHT_JSON_OUTPUT_NAME. The gate has no model in the loop.
    string AcceptanceCommand = "npx playwright test --reporter=json",
    /// The file-size ratchet (block, 1000 lines unless set); see FileSizePolicy.
    FileSizePolicy? FileSize = null)
{
    /// The file-size ratchet in force (the default when none was resolved, as in tests that build settings by hand).
    public FileSizePolicy FileSizeRule => FileSize ?? FileSizePolicy.Default;
}

public sealed record UiSettings(
    /// .factory/ui-contract.yaml: the UI items a human says must keep working (used when `quality.ui` is on).
    IReadOnlyList<UiItem>? UiContract = null,
    /// Runs the generated page tests (`ui-contract/tests/*.page.test.tsx`) in integration verify, in the runner image; Vitest's
    /// JSON reporter must write its report (it prints its path); the default reporter prints each failure with its diff and step timeline, the HTML reporter writes `.vitest/`. FACTORY_UI_CMD.
    string UiCommand = UiPageCheck.DefaultCommand,
    /// Raw-value ban over generated UI (stylelint writing JSON to $FACTORY_LINT_REPORT). Runs in integration
    /// verify only when the handover froze design tokens; null is off.
    string? TokenLintCommand = null,
    /// Renders each element in each state and breakpoint and writes PNGs to $FACTORY_SCREENSHOT_DIR for one human
    /// review at freeze (FACTORY_SCREENSHOT_CMD); null is off. Never a gate.
    string? ScreenshotCommand = null,
    /// Runs the generated holdout test (`ui-contract/tests/*.holdout.test.tsx`) in a scratch copy of the integration branch; Vitest's JSON
    /// reporter must write its report. The comparison is ARIA only, so no runner image is needed. FACTORY_UI_HOLDOUT_CMD.
    string UiHoldoutCommand = "npx vitest run --project ui-holdout --reporter=json",
    /// How many times one holdout (screen, or screen and criterion) may fail on one work item before a person decides. FACTORY_HOLDOUT_RETRIES.
    int HoldoutRetries = 2,
    /// Most UI mutants tried per screen (FACTORY_UI_MUTANTS_MAX); the rest are cut in generate order and the cut is logged.
    int UiMutantsMax = 40);

public sealed record CodegenSettings(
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
    bool CodegenSkeletons = false);

public sealed record MergeSettings(
    /// From the target repo's .factory/policy.yaml; null is the default (auto).
    MergePolicy? MergePolicy = null);
