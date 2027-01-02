# Architecture — factory-s2 (System 2: coding pipeline)

> Living document. Updated at the end of every /plan execution and
> whenever module boundaries or interfaces change.
> Source of truth for blast radius assessment, onboarding, and enterprise
> architecture aggregation.
> Change history (dated notes on what each change added): [docs/changes/history.md](docs/changes/history.md).

> Current state: context source is `FACTORY_CONTEXT_SOURCE=none|file|designc` (default `none`; `file` needs `FACTORY_CONTEXT_DIR`, `designc` needs `FACTORY_DESIGNC_CORE`).

## System Overview

System 2 of the design-to-code factory. It takes a handover frozen by System 1 (Designc) and
turns it into merged code in a target repo:
- A planner agent drafts tasks.
- F# rules validate the plan and dispatch it into teams and waves.
- A per-team task loop drives the agents (task planner, TestAuthor, Implementer) inside scoped git
  worktrees. Their commands run in a Docker sandbox.
- Deterministic verify decides pass or fail: red evidence, green, a stashed-implementation run and
  a pass-to-pass check.
- Integration verify runs the whole suite, PObserve and each bound decision's checks.
- A merge policy (review by default, auto or tiered, with hard blocks) opens the PR; review stops there for a person to merge.

Every step is written to the run ledger and projected into the registry ledger for System 3. Agents
propose; deterministic code decides. The canonical domain vocabulary is
`Designc/app/UBIQUITOUS_LANGUAGE.md`: System 1 owns the contract and this repo adopts its terms.

## Tech Stack

| Layer | Technology | Version |
|-------|-----------|---------|
| Rules (domain) | F# library, FS0025 as error | FSharp.Core 8.0.102, net9.0 |
| Harness | C# library | net9.0; Microsoft.Agents.AI(.OpenAI) 1.15.0, Anthropic 12.49.0, Microsoft.AgentGovernance [5.0.0], OpenTelemetry 1.19.1, YamlDotNet 18.1.0 |
| Host | C# console app, MAF workflows | Microsoft.Agents.AI.Workflows 1.15.0 |
| Sandbox image | Docker Engine CLI, `docker/runner` | .NET 9 SDK, JDK 17, P 3.1.0, PObserve CLI built from p-org/P@260da928 |
| Sidecar / parser | Python 3 (router sidecar), Java 17 (PObserve parser) | — |
| Tests | F# console runner (Core), xUnit 2.9.2 (integration; Docker and live tests opt-in) | `dotnet run --project tests/Factory.Core.Tests`, `dotnet test tests/Factory.Integration.Tests` |

## C4 Level 2 — Container Diagram

```mermaid
C4Container
  title factory-s2 — Container View
  Person(eng, "Engineer", "Runs factory-s2; approves merges (/approve comments or console)")
  System_Ext(s1, "System 1 (Designc)", "Freezes handovers; resolves needs-decisions in the registry")
  System_Ext(llm, "Model provider", "Vertex AI (ADC), Anthropic API, or an OpenAI-compatible gateway")
  System_Ext(gh, "GitHub / Azure DevOps", "PRs via gh or az CLI; approval comments and merge on GitHub")
  System_Ext(otel, "Langfuse / OTLP collector", "Traces (optional)")
  Container(cli, "factory-s2 CLI", "C# / MAF", "validate | dispatch | run [--since] | rerun; hosts the S2 workflow")
  Container(harness, "Factory.Harness", "C# library", "Agents, tool policy (ACS), configurator, ledger, sandbox, registry I/O, telemetry")
  Container(core, "Factory.Core", "F# library", "Paths, plan validation, dispatch, task state, evidence, regression, merge, closure, regeneration, codecs")
  Container(sandbox, "factory-s2-runner", "Docker container per team", "Agent and verify commands; network none apart from the gated restore; pobserve-check")
  Container(router, "Router sidecar", "Python HTTP", "Turn routing (optional; heuristic fallback)")
  ContainerDb(ledger, "Run ledger", "JSONL (Postgres DDL drafted)", "Append-only run events, replayed on resume")
  ContainerDb(registry, "Registry", "git repo (Designc)", "Handovers, ledger.jsonl projection, needs-decisions")
  ContainerDb(repo, "Target repo", "git + worktrees", "Integration branch, one worktree per team, .factory/policy.yaml")
  Rel(eng, cli, "Runs")
  Rel(s1, registry, "Freezes handovers, resolves NDs")
  Rel(cli, registry, "Reads handovers, projects ledger, raises NDs")
  Rel(cli, core, "Validates, dispatches, transitions")
  Rel(cli, harness, "Builds agents, runs commands")
  Rel(harness, core, "Domain types")
  Rel(harness, llm, "Chat")
  Rel(harness, sandbox, "docker exec")
  Rel(harness, router, "POST /decide")
  Rel(harness, otel, "OTLP spans")
  Rel(cli, repo, "git worktree/commit/merge")
  Rel(cli, gh, "PRs, comments, merge")
  Rel(harness, ledger, "Appends")
```

## Module Map

| Module | Responsibility | Key Types | Dependents | Integrations |
|--------|---------------|-----------|------------|-------------|
| `Factory.Core/Paths.fs` | Safe globs: create, match, overlap (over-approx), containment (under-approx) | `PathPattern` | Domain, PlanValidator, Dispatcher, Merge, Json, Interop, ScopedWorkspace, DesigncHandoverReader, Briefs, TeamRunner | — |
| `Factory.Core/ProjectFileChange.fs` | Allow-list for changes to files `dotnet restore` reads (project files, Directory.Packages.props; nuget.config/global.json/.props/.targets refused) | `ProjectFileChange.review` | Interop, RestoreGate | — |
| `Factory.Core/Domain.fs` | Handover, plan and verify types | `Handover`, `ElementSpec`, `BoundDecision`, `PlannedTask`, `VerifyEntry` | every Core module after it, Harness, S2, tests | — |
| `Factory.Core/ContextPack.fs` | Context pack for acting turns: deterministic defaults, validated nominations (never blocking), task-written files, budget fitting (60k chars) | `ContextPack`, `Selection`, `PackFile` | TaskLoop, ScopedWorkspace (submit_approach), Briefs | — |
| `Factory.Core/Review.fs` | Review types and pure rules: findings (must cite a diff line), unified-diff parsing, validation, routing (weak tests -> TestAuthor), re-review limits, independence | `Finding`, `FindingCategory`, `ReviewResult`, `ReviewEvidence`, `Independence`, `Diff`, `Review` | TaskState, Json, Interop, TaskLoop | — |
| `Factory.Core/PlanValidator.fs` | Plan rules (collects all errors); sole constructor of `ValidatedPlan` | `PlanError`, `ValidatedPlan` | Dispatcher, Interop, S2 | — |
| `Factory.Core/Dispatcher.fs` | Overlapping writes -> teams; team DAG -> waves | `Team`, `Wave`, `DispatchPlan` | Merge, Json, Interop, S2 | — |
| `Factory.Core/TaskState.fs` | Task lifecycle, budgets, phases (TestAuthor/Implementer); `Passed` needs three-gate evidence; `replay` | `TaskState`, `TaskEvent`, `RedEvidence`, `VerifiedEvidence`, `Limits` | Json, Interop, RegistryLedgerProjector, TeamRunner | — |
| `Factory.Core/Regression.fs` | Pass-to-pass: baseline-passing tests that no longer pass | `TestResult` | Interop, VerifyRunner | — |
| `Factory.Core/Suite.fs` | The full suite of a repo that names none: `dotnet test` at a single root entry, else every test project; `npm test` where a package has a test script; else none | `SuitePlan`, `Suite.discover` | SuiteDiscovery | — |
| `Factory.Core/PackageJsonChange.fs` | Allow-list for npm restore inputs (registry specs only, no install-time scripts, lockfile from the pinned registry) | `PackageJsonChange` | RestoreGate (via `Core.ReviewRestoreInput`) | — |
| `Factory.Core/Qa.fs` | Judges requirement-level QA tests run on baseline and integrated result: coverage, vacuous, not done, escape | `QaTest`, `QaFinding`, `Qa` | IntegrationVerifyExecutor | — |
| `Factory.Core/Mutation.fs` | Mutant statuses, score, per-file gate over changed lines, confirmed equivalents | `Mutant`, `MutantStatus`, `MutationThresholds`, `MutationViolation`, `Mutation` | TaskLoop, tests | — |
| `Factory.Core/Quality.fs` | Neutral per-function metrics, CRAP, the ratchet (new code meets thresholds, touched code no worse) | `FunctionMetrics`, `QualityThresholds`, `ChangedRange`, `QualityViolation`, `Quality` | TaskLoop, QualityGate | — |
| `Factory.Core/GeneratedBoundary.fs` | Hand-written boundary finding (pure): an added line that calls a pinned operation's path over HTTP, or declares a DTO shadowing a generated schema on the calling side; names the generated symbol to use. Judged by `generated_boundary` in verify and `check_quality` |
| `Factory.S2/Codegen/OpenApiIndex.cs` | Tolerant read of an OpenAPI text: operations (id, method, path) and schema names, for the codegen manifest and the boundary check |
| `Factory.Core/Skeletons.fs`, `Factory.S2/Codegen/SkeletonSeed.cs`, `Factory.S2/Teams/SkeletonGate.cs` | Gap files for handlers (policy `codegen.skeletons`): the pure plan, the seed step after the contracts (takes the Codegen and Workspace groups, the gits and the ledger, not FactoryServices), and the `skeleton_gaps` gate |
| `Factory.Core/ApiScenarios.fs` | API behaviour tests (pure): renders `generated/contracts/api-tests/ScenarioRuntime.g.cs` and one xUnit class per designc scenario (seed rows, call the generated client with the example's request path, query and body (scenarios/3; an example without a request is skipped), compare stored rows), the brief section, JUnit name/kind parsing | `files`, `briefSection`, `filter`, `classify` | Codegen |
| `Factory.Core/PropertyTests.fs` | Idempotent property tests (pure): renders `generated/contracts/properties/<element>/IdempotentTests.cs` and `PropertyRuntime.g.cs` from the handover's `property_tests` and the API scenario examples; no I/O |
| `Factory.Core/UpstreamProofs.fs`, `UpstreamRuntimeText.fs` | Retry and timeout proofs of an arrow (pure): renders `generated/contracts/properties/<element>/UpstreamTests.cs` and `UpstreamRuntime.g.cs` (fake upstream on a loopback port, optional `IUpstreamAdapter`) from `property_tests` entries with `rel`; async arrows and timeouts above 30 s are skipped with the reason |
| `Factory.Core/Units.fs` | Change-handover units (pure): assigns each planned task to a unit and chains unit N after unit N-1's last task; no I/O |
| `Factory.S2/Verify/ApiScenarioCheck.cs` | Integration-verify stage `api-scenarios`: runs the generated tests with `dotnet test` in the serving repo's sandbox, reads JUnit from `$FACTORY_TEST_RESULTS`, logs `api_scenario_failed` per blamed task and `verify` rows `api-scenario:<id>` | `ApiScenarioCheck` | Sandboxes, Ledger |
| `Factory.S2/Verify/FullCheck.cs` | The integration check as one module: unit gates, suites, PObserve, acceptance, UI, API scenarios, token lint, decision checks, contract; plus the drift guards, holdout, UI results, mutants and QA the IntegrationVerifyExecutor calls around it; reads only the Workspace, Verify and Ui groups, and still takes FactoryServices for adapters the sub-checks share | `FullCheck.RunAsync` (checkpoint, resume, PairedMerge, executor) | IntegrationVerifyExecutor, Checkpoint, PairedMerge | Sandbox, registry, ledger |
| `Factory.Core/AllowedEdges.fs` | Design allow list (from `dependencies.json` or relationships): new project/assembly/import edges between elements are violations, baseline pairs are debt (alerted as `asbuilt_edge`); per-repo mode via `AllowListPolicy` | `EdgeKind`, `AllowViolation`, `AllowedEdges` | QualityGate, TeamRunner | — |
| `Factory.Core/RelationshipBrief.fs`, `Harness/Registry/RelationshipDesignsReader.cs` | Arrow design values from `relationships.json` (designc `relationships/1`): the reader checks ends against elements.json; `section` renders the task brief section for arrows at the task's elements (equal ids or whole-segment path ancestry, both directions) | `RelationshipDesign`, `RelationshipBrief` | DesigncHandoverReader, Briefs | — |
| `Factory.Core/EventContracts.fs`, `EventContractsJson.fs`, `Harness/Registry/EventContractsReader.cs`, `S2/Codegen/EventCodegen.cs` | Event contracts from `events.json` (designc `events/1`): the reader checks ends and versions against elements.json; `EventContracts` renders the C# record, its round-trip test, the TS type and the brief section (pure); `EventCodegen` chooses the repos and feeds `CodegenPhase` (constructed from the Codegen and Workspace groups, the `ICodeGenerator`, the gits and the ledger; no FactoryServices), which seeds the files under `generated/contracts/` | `EventContract`, `EventContracts` | DesigncHandoverReader, CodegenPhase, Briefs, GeneratedBoundary | — |
| `Factory.Core/Invariants.fs` | Model-owned taste rules from `invariants.json` (designc `invariants/1`): closed rule menu (`structured-logging`), per-language detection of string-built log calls, scope by element, ratchet on line text (existing findings are debt), `explain` template | `ModelInvariant`, `InvariantFinding`, `Invariants` | InvariantGate, ArchCheck | — |
| `Factory.S2/Quality/InvariantGate.cs`, `Teams/TaskLoop.Invariants.cs` | Judges a task's touched files against the base (`TaskAsync`), per-file hook `ForFile`; verify stage `invariants` (mode shared with the allow list) and the `check_quality` part | `InvariantGate` | TeamRunner, TaskLoop.Check | — |
| `Factory.Core/Fitness.fs` | Hand-written forbid rules (`forbid`, `forbidNamespaces`) | `CodeEdge`, `ForbiddenDependency`, `RuleViolation`, `Fitness` | QualityGate | — |
| `Factory.Core/UiGuard.fs` | UI regression rule: contract/baseline items gone (or tests now skipped) and not authorised are violations | `UiItem`, `UiItemKind`, `UiViolation`, `UiGuard` | UiGate | — |
| `Factory.Core/Probe.fs` | Baseline probe (pure): which in-scope elements the base branch already satisfies, from their frozen `fail_to_pass` tests; brief section, plan rule, probe.json codec (/2 per-repo commits; reads /1), check routing by repo | `ProbeCheck`, `ProbeVerdict`, `ElementProbe`, `ProbeReport`, `Probe` | Interop, BaselineProbe | — |
| `Factory.Core/HandoverClosure.fs` | Handover outcome: delivered only when merged and every decision check passed | `HandoverOutcome` | Interop, RegistryLedgerProjector | — |
| `Factory.Core/Regeneration.fs` | Re-frozen handover vs plan: changed decisions -> tasks to re-run | `Regeneration` | Interop, S2 (Dispatcher, TeamRunner) | — |
| `Factory.Core/Merge.fs` | Merge tier (max over rules), enforcement (review/auto/tiered), hard blocks | `MergeTier`, `MergePolicy`, `MergeEnforcement`, `MergeBlock`, `MergeVerdict` | Interop, MergePolicyFile, MergeExecutor | — |
| `Factory.Core/Json.fs` | Plan/handover/dispatch/task-event codecs | — | Interop | — |
| `Factory.Core/Interop.fs` | C#-friendly facade | `Core`, `PlanValidation`, `FactoryRejectedException` | Harness, S2 | — |
| `Factory.Harness/FactoryAgents.cs` | Builds every agent: provider client per tier, governed tool calls, gen_ai spans | `GatewayOptions`, `ModelProvider`, `AgentScope`, `FactoryAgents` | S2 executors, TaskLoop | Anthropic API / OpenAI-compatible gateway |
| `Factory.Harness/ModelGateways.cs` | Implementer and reviewer gateway options from env (`FACTORY_REVIEWER_*`, each falling back to the implementer's), model family, start-up independence check (same-family refused unless `FACTORY_REVIEWER_SAME_FAMILY=allow` and merges are dry-run) | `ModelGateways` | FactoryAgents, Program | — |
| `Factory.Harness/ToolPolicy.cs` | Role allow-list (fallback and contract double) | `IToolPolicy`, `RoleAllowListPolicy`, `Roles` | FactoryAgents, AcsToolPolicy | — |
| `Factory.Harness/Governance/AcsToolPolicy.cs` | AGT/ACS policy per role from `policies/s2/*.yaml` | `AcsToolPolicy` | Program | Microsoft.AgentGovernance |
| `Factory.Harness/TurnBudget.cs`, `ToolResultTrimmer.cs` | Per-turn tool-call cap (warn 12, stop 15, `check_quality` exempt); stubs tool results older than the last 5 in what the model sees | `TurnBudget`, `TrimmingChatClient` | FactoryAgents, TaskLoop | — |
| `Factory.Harness/Configurator.cs` | plan/act/escalate + tier: heuristic, HTTP router, fallback | `IConfigurator`, `HeuristicConfigurator`, `HttpConfigurator`, `FallbackConfigurator` | TaskLoop, Program | Router sidecar (HTTP) |
| `Factory.Harness/ScopedWorkspace.cs` | Agent tools; refuses writes outside the phase's paths; runs commands in the sandbox | `ScopedWorkspace`, `TurnSignals` (incl. `submit_approach`, `Capped`) | TaskLoop, Planner | File system, sandbox |
| `Factory.Harness/Sandbox/*` | Command sandbox: Docker container per team (default) or scrubbed local | `ISandboxFactory`, `ICommandSandbox`, `DockerSandbox`, `LocalSandbox`, `RestoreGate`, `HeavyGate`, `GatedSandboxFactory` | ScopedWorkspace, VerifyRunner, TeamRunner, Program | Docker Engine CLI |
| `Factory.Quality.FSharp/FSharpMetrics.fs` | F# quality adapter: FSharp.Compiler.Service parse (syntax only) to neutral `FunctionMetrics` (cyclomatic from if/loops/match clauses/`&&`/`||`); own project so the compiler dependency stays out of Core; depends on Core only | `FSharpMetrics.measure` | `QualityGate` | FSharp.Compiler.Service 43.8.400 (pins FSharp.Core 8.0.400) |
| `Factory.Harness/Registry/*` | Context bundle sources (`IContextSource`: file, designc CLI, none; any failure is `Missed`, never an exception; unwired until 2c); Designc handover reader (hash-checked, conforms to Designc's `elements.json` contract; never parses the DSL); ledger projection (tasks, needs-decisions, checks, `asbuilt_edge` debt, handover closed); needs-decision ids/resolutions | `DesigncHandoverReader`, `RegistryLedgerProjector`, `RegistryNeedsDecisions` | HandoverInput, executors | Registry repo files |
| `Factory.Harness/Policy/MergePolicyFile.cs` | `.factory/policy.yaml` + env override | `MergePolicyFile` | FactorySettings | Target repo file |
| `Factory.Harness/Telemetry/FactoryTelemetry.cs` | OTel attribute contract, run/task spans, task_passed score, tracer provider | `FactoryTelemetry` | FactoryAgents, Workflow, TaskLoop, Program | OTLP (Langfuse) |
| `Factory.Harness/Ledger.cs` | Ledger events (trace_id on every row), JSONL impl | `ILedger`, `LedgerEvent`, `LedgerKinds` | most of Harness and S2 | File system |
| `Factory.Harness/ProcessRunner.cs` | Process with timeout + tree kill | `ProcessRunner`, `ProcessResult` | Sandboxes, GitWorkspace, Integrations | OS processes |
| `Factory.S2/Workflow.cs` | MAF graph + host (merge-approval RequestPort) | `S2Workflow`, `WorkflowHost` | Program, tests | MAF runtime |
| `Factory.S2/Executors/*` | Planner (reuses the previous plan on `--since`), PlanValidator, Dispatcher (writes regeneration.json), Waves (needs-decision park/resume), IntegrationVerify, Merge, Finalize | executor classes, `Messages.cs` | Workflow | Registry |
| `Factory.S2/Merge/PullRequestBody.cs` | The code PR body: `GatherAsync` reads the ledger into plain facts (verdict, decisions, tasks, review findings, install scripts, quality, flaky, UI-skipped, baseline, answered questions, split merge order), a pure `Build` renders them | `PrBodyFacts`, `PrBodySections`, `PullRequestBody` | MergeExecutor | ledger, registry (answered questions) |
| `Factory.S2/Teams/TeamRunner.cs` | Per-team loop; TaskLoop drives one task (red, green, stash check, P2P, scope); carries regeneration-unaffected tasks | `TeamRunner`, `TaskLoop`, `TeamResult` | WaveExecutor, TaskRerun | — |
| `Factory.S2/Teams/Reviewer.cs`, `AgentReviewer.cs` | The review seam: `IReviewer` (+ `Independence`), request/verdict types; the agent implementation runs `Roles.Reviewer` read-only with `submit_review` and treats any turn without it as malformed; `ConfirmEquivalentsAsync` asks which TestAuthor equivalence claims it accepts (`confirm_equivalents`; no answer = none) | `IReviewer`, `ReviewRequest`, `ReviewVerdict`, `AgentReviewer` | TaskLoop, FactoryServices, Program | Reviewer model pool |
| `Factory.S2/Teams/TaskRerun.cs` | k independent attempts at one task: pass rate, turns, tokens | `TaskRerun`, `RerunReport` | Program (`rerun`) | — |
| `Factory.S2/Teams/Briefs.cs` | Per-turn briefs (incl. the PObserve logging contract); prompts from `prompts/*.md` | `Briefs` (`Task` takes the context pack, returns `TaskBrief`: stable part + turn part) | TaskLoop, Planner | — |
| `Factory.S2/Verify/*` | Verify entries in the sandbox, each from the tree as found, cleanup always, JUnit parsing, baseline/regression | `VerifyRunner`, `VerifyOutcome`, `JUnit` | TaskLoop, IntegrationVerify | Sandbox, GitWorkspace |
| `Factory.S2/Quality/*` | C# adapters (Roslyn syntax metrics, Cobertura join, csproj edges) and the task-diff gate; policy from `.factory/policy.yaml` `quality:` (`QualityPolicyFile`; UI guard: `quality.ui` + `UiContractFile`) | `CSharpMetrics`, `Cobertura`, `CsprojEdges`, `QualityGate`, `StrykerReport`, `IMutationRunner`, `EslintMetrics`, `IQaRunner`, `QaGate`, `UiInventory`, `UiGate`, `TsImportEdges`, `TsGate` | TaskLoop (`QualityOutcomeAsync`, `check_quality`) | GitWorkspace, Roslyn |
| `Factory.S2/Git/GitWorkspace.cs` | Integration branch, worktree per team, stash, leave-as-found, idempotent merges | `GitWorkspace` | TeamRunner, TaskRerun, VerifyRunner, executors | git |
| `Factory.S2/CliHelp.cs` | The command table: each command's help (group, usage, flags, example, exit codes), what it needs before it starts (`CommandNeeds`: config file, sandbox preflight, run preflight) and its entry point (`Run`; every command has one, and `Program.cs`'s switch keeps only `help`). Drives dispatch, `help`, `help <command>` and `--help`; checked against `Program.cs` and docs/cli.md by `CliHelpTests`. Adding a command is one entry here plus its docs/cli.md section | `CliHelp`, `CliCommand`, `CommandNeeds`, `CommandInput` | Program | — |
| `Factory.S2/Commands/*` | Command entry points that had lived inline in `Program.cs`: `PlanCommands` (validate, dispatch, check), `RegistryCommands` (digest, pull-plan, metrics, compare-browser, parity-decisions, intake, gate-shadow), `BudgetCommands` (budget, budget-import, router-stats), `VerifyCommands` (parity, preview, replay), `RunCommands` (repro, rerun, qa, verify, ci-report, mutation-full), `UxReviewCommand`, `JiraMirrorCommand`, `CloseCommand`, `RunCommand` with its gates in `RunPreflight` (handover, budget, repair; `run` gets the runner-image problem the run preflight found as `CommandInput.StaleImage`) (one each, split into small steps); each takes a `CommandInput` and writes to its writers | `PlanCommands`, `RegistryCommands`, `BudgetCommands`, `VerifyCommands`, `RunCommands`, `UxReviewCommand`, `JiraMirrorCommand`, `CloseCommand`, `RunCommand`, `RunPreflight` | CliHelp table | Registry, ledger |
| `Factory.S2/RunClose.cs` | `factory-s2 close`: confirms a person merged a `ready_for_review` run, re-runs the integration suite on the merged commit, and logs the merge when green, so the handover closes | `RunClose` | Program, RegistryLedgerProjector (reads its row) | git, gh / az CLI, sandbox |
| `Factory.S2/Integrations.cs` | PRs (gh / az / dry-run), approval comments, merged-PR lookup, human channel | `IPullRequests`, `IApprovalComments`, `IMergedPullRequests`, `GhCliPullRequests`, `AzCliPullRequests`, `IHumanChannel` | MergeExecutor, WorkflowHost, Program | GitHub (gh CLI), Azure DevOps (az CLI) |
| `Factory.S2/HandoverInput.cs` | `--handover` file or Designc dir -> frozen JSON | `HandoverInput` | Program | Registry |
| `Factory.S2/FactoryServices.cs` | `FactorySettings.FromEnvironment` (env + policy files into the groups), the service bag (dependencies, `ForRepo`, `PullRequestsFor`, `StageAsync`, `LogAsync`) | `FactorySettings`, `FactoryServices`, `RegenerationFile` | every executor, TeamRunner, TaskRerun, Program | env vars |
| `Factory.S2/FactorySettings.Groups.cs` | The settings groups, one per owning module: `Workspace` (paths, repos, references, run-dir helpers), `Tasks` (limits, allow-list, browser tool), `Verify` (test/acceptance commands, quality/npm/contract policy, file-size ratchet), `Ui`, `Codegen`, `Merge`; read as `settings.Verify.AcceptanceCommand`, `settings.Workspace.RunDir(id)` | `WorkspaceSettings`, `TaskSettings`, `VerifySettings`, `UiSettings`, `CodegenSettings`, `MergeSettings` | every executor, TeamRunner, TaskRerun, Program | env vars, `.factory/*.yaml` |
| `Factory.S2/RunFiles.cs` | Re-reads and re-validates the run folder's handover, plan, dispatch and rerun list at each step | `RunFiles` (`Handover`, `ValidatedPlan`, `Dispatch`, `Rerun`) | every executor, TeamRunner, Program | run folder |
| `Factory.S2/RunRouting.cs` | Catalog routing for a run (`RouteAsync`, `EnsureRoutedAsync`), imported prices and the cost of a turn; one instance per services; a `ForRepo` copy gets its own, seeded from the original | `RunRouting` (`FactoryServices.Router`) | PlanningExecutors, RunExecutors, TeamRunner | ledgers, budget store |
| `Factory.S2/UiPlacements.cs` | Where pages and popups live on the base branch: missing placements, popup files to build, the layout decision | `UiPlacements` | PlanningExecutors | GitWorkspace |
| `docker/runner` | Runner image (`build.sh`) | — | DockerSandbox (by image name) | Docker |
| `tools/pobserve-parser` | `EventLineParser` (`pobserve <event> <payload> key=<id>` -> P events, one partition per key), `pobserve-check` | — | runner image, `FACTORY_POBSERVE_CMD` | PObserve CLI |
| `tools/router-sidecar` | `/decide` HTTP sidecar; `router_adapter.py` is the one binding point (none bound yet) | — | HttpConfigurator | Routing model (unbound) |
| `policies/s2/*.yaml` | ACS policies per role (`planner`, `task-planner`, `reviewer`, `test-author`, `implementer`) | — | AcsToolPolicy | — |

## Module Dependency Diagram

```mermaid
graph TD
  subgraph Core["Factory.Core (F#, no deps)"]
    Paths --> Domain
    Domain --> PlanValidator
    PlanValidator --> Dispatcher
    Domain --> TaskState
    Domain --> Regression
    Domain --> HandoverClosure
    Domain --> Regeneration
    Dispatcher --> Merge
    TaskState --> Json
    Dispatcher --> Json
    Json --> Interop
    Regeneration --> Interop
  end
  subgraph Harness["Factory.Harness (C#)"]
    Ledger
    ProcessRunner
    ToolPolicy
    AcsToolPolicy --> ToolPolicy
    Configurator
    Sandbox --> ProcessRunner
    ScopedWorkspace --> Sandbox
    FactoryAgents --> ToolPolicy
    FactoryAgents --> Ledger
    FactoryAgents --> Telemetry
    Registry
    MergePolicyFile
  end
  subgraph S2["Factory.S2 (C#, MAF host)"]
    Program --> Workflow
    Program --> DevSessionCommand
    DevSessionCommand --> GitWorkspace
    DevSessionCommand --> Sandbox
    DevSessionCommand -->|optional trusted local profile| DevSessionCheckProfile
    DevSessionCheckProfile -->|sampled files in a temporary directory| Sandbox
    DevSessionCheckProfile -->|input hash and optional sampled model digest| DevSessionValidation
    DevSessionCheckProfile -->|result and optional exit message| DevSessionValidation
    DevSessionCommand -->|publish current advisory result| DevSessionValidation
    Program --> TaskRerun
    Workflow --> Executors
    Executors --> TeamRunner
    TaskRerun --> TeamRunner
    TeamRunner --> Briefs
    TeamRunner --> ContextPack
    TeamRunner --> Reviewer["IReviewer / AgentReviewer"]
    Reviewer --> FactoryAgents
    TeamRunner --> VerifyRunner
    TeamRunner --> GitWorkspace
    VerifyRunner --> Sandbox
    VerifyRunner --> GitWorkspace
    Executors --> Integrations
    Executors --> Registry
    Executors --> FactoryServices
  end
  Harness --> Core
  S2 --> Harness
  S2 --> Core
  BuildPanel["designc Build panel"] -->|dev-session-status with advisory check results| DevSessionCommand
  Configurator -. HTTP .-> Router["tools/router-sidecar"]
  Sandbox -. docker .-> Runner["docker/runner (+ pobserve-check)"]
  CoreTests["Factory.Core.Tests"] --> Core
  IntTests["Factory.Integration.Tests"] --> S2
  DesigncRelay["designc mockup relay"] <-->|draft and committed revision| PreviewPage["UI preview kit / mockup-page.tsx"]
  PreviewPage --> PreviewRules["mockup-logic.ts"]
  PreviewPage --> SpecPreview["SpecPreview and app registry"]
```

## High-Centrality Modules

Modules with multiple dependents — highest blast radius on change.
Used by structural-centrality-guard to determine escalation threshold.

| Module | File Path | Dependent Count | Dependents |
|--------|-----------|----------------|-----------|
| Domain | `src/Factory.Core/Domain.fs` | 12+ | every Core module after it, Harness, S2, tests |
| Paths | `src/Factory.Core/Paths.fs` | 10 | Domain, PlanValidator, Dispatcher, Merge, Json, Interop, ScopedWorkspace, DesigncHandoverReader, Briefs, TeamRunner |
| Ledger | `src/Factory.Harness/Ledger.cs` | 9 | FactoryAgents, DockerSandbox, RegistryLedgerProjector, VerifyRunner, FactoryServices, PlanningExecutors, RunExecutors, TeamRunner, TaskRerun |
| FactoryServices | `src/Factory.S2/FactoryServices.cs` | 7 (gained `Reviewer`) | PlanningExecutors, RunExecutors, Workflow, TeamRunner, TaskRerun, Messages, Program |
| Sandbox | `src/Factory.Harness/Sandbox/ICommandSandbox.cs` | 6 | Local/DockerSandbox, ScopedWorkspace, VerifyRunner, FactoryServices, TeamRunner, Program |
| Interop | `src/Factory.Core/Interop.fs` | 6+ | every Harness/S2 file that uses `Core.*` |
| PlanValidator | `src/Factory.Core/PlanValidator.fs` | 5 | Dispatcher, Interop, FactoryServices, PlanningExecutors, Program |
| Telemetry | `src/Factory.Harness/Telemetry/FactoryTelemetry.cs` | 4 | FactoryAgents, Workflow, TeamRunner, Program |
| TaskState | `src/Factory.Core/TaskState.fs` | 5 | Json, Interop, Review (types), RegistryLedgerProjector, TeamRunner |
| ProcessRunner | `src/Factory.Harness/ProcessRunner.cs` | 4 | DockerSandbox, LocalSandbox, GitWorkspace, Integrations |
| Regeneration | `src/Factory.Core/Regeneration.fs` | 4 | Interop, FactoryServices, PlanningExecutors, TeamRunner |

## Integration Points

| System | Protocol | Direction | Canonical Name | Notes |
|--------|---------|-----------|---------------|-------|
| System 1 registry | Files (git repo) | In/Out | Designc registry | Reads `handovers/<id>/` (hash-checked; elements, code areas, risk, relationships and events from Designc's `elements.json`, schema `designc.handover.elements/1` or `/2`); appends the S2 projection to `ledger.jsonl`; needs-decisions raised there with `payload.options`, resolved with `payload.option` and/or `payload.note` |
| Model provider | HTTPS | Out | Vertex AI (ADC), Anthropic API, or an OpenAI-compatible gateway | `FACTORY_PROVIDER=vertex|anthropic|openai`; `FACTORY_ROUTING=catalog` (Vertex only) picks models per task from `catalog/models.yaml` (`FACTORY_CATALOG` overrides the path); key never reaches sandbox, ledger or traces |
| GitHub | gh CLI | Out/In | GitHub | PR create, `/approve` and `/verified` comments from the allow-list, squash merge; dry-run writes to `.factory/runs/<id>/` |
| Azure DevOps | az CLI (`azure-devops` extension) | Out/In | Azure DevOps | PR create/reuse, auto-complete with squash, completed-PR lookup at `close`; org/project/repo from the `origin` remote |
| git | CLI | Out | target repo | integration branch, worktrees under the state dir |
| Podman / Docker Engine (`FACTORY_CONTAINER_ENGINE`, default podman) | CLI | Out | factory-s2-runner | container per team, `--network none` for its whole life; the restore runs in a separate short-lived container on the bridge, started only when RestoreGate passes; sources pinned to nuget.org. On native Windows podman runs in a VM: the worktree is mounted at `/work` and `ICommandSandbox.ToSandbox`/`ToHost` (`PathMap`) translate every path that crosses, the container user is `FACTORY_CONTAINER_USER` (`0:0` by default there; `setup --section sandbox` tests `0:0`, `1000:1000`, `keep-id`), and `SandboxPreflight.ProblemAsync` asks the engine whether the machine runs, the image exists and the VM has 4 GB. Untested on Windows until its first real run |
| Router | HTTP `/decide` | Out | Router sidecar | optional (`FACTORY_ROUTER_URL`); heuristic fallback, decider ledgered |
| Langfuse / OTLP | OTLP | Out | Langfuse | only when `OTEL_EXPORTER_OTLP_ENDPOINT` set; content off unless `FACTORY_OTEL_CAPTURE_CONTENT=1` |
| PObserve | CLI in the runner image | Out | PObserve | `pobserve-check <specs> <Spec> <logs>` via `FACTORY_POBSERVE_CMD`; exit 2 spec violation, 4 parse error |
| Human | Console / RequestPort | In/Out | — | merge approval without `--github` (and on `--azdo`) |

## Domain Rules Extracted

| Rule | Location | Type | Notes |
|------|---------|------|-------|
| The task-planner's context nominations are validated and never block (bad paths are reported back, defaults remain); the selection is frozen at the approach turn and recovered from the `task_plan` ledger row, contents are read fresh each turn | `ContextPack.fs`, `TaskLoop.PlanTurnAsync`/`ContextPackAsync` | Invariant | context, review and quality gates |
| An acting turn is capped at 15 tool calls (`check_quality` exempt); at the cap it counts as done and verify (or the red run) judges the worktree | `TurnBudget.cs`, `FactoryAgents.GovernedToolCallAsync`, `TaskLoop.ActTurnAsync` | Invariant | live1: a 514k-token, 31-call TestAuthor turn |
| A task cannot pass without a review of its green diff: findings must cite a line in the diff (the rest are dropped and ledgered), design findings are advice, weak tests go to the TestAuthor first; three blocking rounds, then it parks for a designer (accept / reject / send back); a malformed review is asked for once more, then parks, never passes; a re-review may add findings only on lines the fix changed | `Review.fs`, `TaskState.fs` `Reviewing`, `TaskLoop.ReviewAsync` | Invariant (type-enforced gate) | context, review and quality gates |
| The reviewer is a different pool from the implementer; unknown model family counts as the same; same-family needs `FACTORY_REVIEWER_SAME_FAMILY=allow` and dry-run merges, and is stamped `independence: same-family` on the ledger and PR | `ModelGateways.cs`, `PullRequestBody.ReviewSection` | Invariant | context, review and quality gates |
| `Verified` needs red evidence, all-green automated outcomes and a stashed-impl run that fails; `Passed` also needs the review | `TaskState.fs` `VerifiedEvidence` | Invariant (type-enforced) | private ctors |
| TestAuthor writes only `testWrites`, Implementer only `writes`; disjoint | `PlanValidator.fs`, `ScopedWorkspace.cs` | Invariant | scope enforced by tools and after each turn |
| A test that passed in the team baseline and fails now blocks green (P2P) | `Regression.fs`, `TaskLoop` | Business rule | missing test counts as failing |
| Every `pobserve-check` call in a verify command passes exactly `<specs-dir> <SpecName> <logs>` | `PlanValidator.fs` `PObserveCheckArity` | Invariant | live3: a 2-arg call always exits 1 |
| The planner submits its plan only through `submit_plan`; the tool runs PlanValidator and returns its errors, at most 3 submissions per turn; PlanValidatorExecutor stays the gate (no submission is a rejection) | `ScopedWorkspace.PlannerTools`, `PlanningExecutors.cs` | Contract | live5: free-text plan JSON broke on a raw newline; each rejection cost a fresh turn |
| A negative PObserve check is `pobserve-check --expect-violation` (exit 0 only on an assertion); `! pobserve-check` is rejected (NegatedPObserveCheck); logs with no spec events exit 3, never a vacuous pass | `PlanValidator.fs`, `tools/pobserve-parser/pobserve-check` | Contract | live5: `!` passes on a compile failure or garbled line; an empty log "held" |
| Events are logged as `pobserve <event> <payload> key=<id>` lines (scalar payload or none; key optional, each key its own spec instance) | `prompts/planner.md`, `Briefs.Task`, `EventLineParser.java` | Contract | live3: the planner prescribed JSONL; live4: unkeyed events from 5 bookings read as lost updates |
| A red run with any check the sandbox could not run (NU1301, exit 127) is no evidence: the task parks, source `environment` | `TaskState.fs` `RedRun.classify`, `TaskLoop.TestsDoneAsync` | Business rule | before the Implementer's first turn |
| An integration whose every failing check the sandbox could not run (exit 127, NU1301, MSB1003) ends `integration_unrunnable`: nothing ran against the code; one code failure keeps it `integration_failed` | `TaskState.fs` `IntegrationRun.classify`, `IntegrationVerifyExecutor` | Business rule | resume with `--run-id` once the image or `integration.testCommand` is fixed |
| In the container, a decision check's leading `.venv/bin/python` (the registry's host venv) runs as the image's `python3`, which carries designc | `HostVenv`, `VerifyRunner.RunCommandAsync` | Environment rule | only decision checks, only `docker`; the ledger row keeps the declared command |
| The full suite command is the repo's `integration.testCommand` from the base checkout's policy file, so no task can change what judges it | `IntegrationPolicyFile`, `FactorySettings.FromEnvironment` | Security rule | absent = `FACTORY_INTEGRATION_TEST_CMD`, else discovered (`Suite.discover`): a repo with no test project yet has no suite (`no_suite`), not a failure |
| Checks (baseline, red, green + P2P, stash check) leave the worktree as they found it | `GitWorkspace.LeaveAsFoundAsync`, `TaskLoop`, `TaskRerun` | Invariant | generated output never reaches a commit |
| Each verify check starts from the tree as found: files and created directories (ignored ones too) are removed before the next check; bin/, obj/, node_modules/ are kept | `VerifyRunner.RunTaskAsync`, `GitWorkspace.LeaveAsFoundAsync` | Invariant | one check cannot break another |
| The Implementer may hand broken tests back to the TestAuthor (`Ready(Implementer) -> Ready(TestAuthor)`); shares the turn budget and needs a new red run | `TaskState.fs` `ReturnedToTestAuthor`, `TaskLoop` | Business rule | instead of parking on a needs-decision |
| `ValidatedPlan` only constructible by `PlanValidator.validate` | `PlanValidator.fs` | Invariant | internal ctor |
| Every task needs ≥1 automated verify under its testWrites or a protected path; every bound decision covered | `PlanValidator.fs` | Business rule | "nothing done without a check" |
| Merge: blocks (scope leak, protected path, pending manual check) stop every mode; review (default) never merges, the run ends `ready_for_review` at the PR; auto merges on green; tiered needs approvals by tier | `Merge.fs` | Business rule | thresholds in `.factory/policy.yaml` (400 lines, low risk) |
| Handover delivered only when merged and every check of every bound decision passed | `HandoverClosure.fs` | Business rule | projected to the registry |
| Regeneration re-runs a task only if it covers or touches the elements of a changed decision | `Regeneration.fs` | Business rule | element-only changes and dependents do not re-run |
| An agent's needs-decision offers ≥2 options (single capital-letter ids, summary, consequence; recommended must be one of them); a resolution naming an option never offered keeps the run parked | `TaskState.fs` `NeedsDecision.optionErrors`/`answer`, `ScopedWorkspace.RaiseNeedsDecision`, `RunExecutors` | Contract | the designer picks instead of composing an answer; harness-raised NDs (configurator, environment) have no options |
| The restore window opens only if every restore input changed since HEAD is on the allow-list (packages, project references, compile items, plain properties; no targets, imports, custom SDKs, property functions or package sources); a refusal is not red evidence and runs no checks | `ProjectFileChange.fs`, `RestoreGate.cs`, `TaskState.fs` `RedRun.classify`, `VerifyRunner` | Security rule | HEAD is trusted: factory commits follow a gated restore; .pproj (P models) is not restored |
| A green task may not take UI away: a data-testid, React Router route or UI test title on the integration branch (or in `.factory/ui-contract.yaml`) that is gone, or a test now skipped, parks the task unless a designer accepted it (answer A, ledgered) | `UiGuard.fs`, `UiGate.cs`, `TaskLoop` (Verifying, Blocked source `ui`) | Business rule | names only: a feature rewritten under the same test id is invisible; on when `quality.ui` is present |
| Stall: N turns with no worktree change -> the task fails (Abandon) with the cause, never a needs-decision; when scope enforcement reverted something every stalled turn the reason names the paths | `Configurator.cs`, `TeamRunner.cs` | Business rule | heuristic |
| At most one plan turn per failed verify, for any configurator; the next turn acts (decider `harness`, derived from the ledger so a resume keeps it) | `TaskLoop.Replan.cs`, `Configurator.cs` | Business rule | heuristic |

## Known Risks

| Area | Risk | Confidence |
|------|------|-----------|
| Restore exfiltration | During the gated restore an agent-chosen package name/version reaches nuget.org, so data could leak in package ids; accepted: containers hold no secrets | Medium |
| MAF version | Pinned at 1.15.0 (NuGet newer); `[MessageHandler]` generator unused (needs .NET 10 Roslyn) | Medium |
| AGT quirk | AGT 5.0.0 `in [..]` conditions never match; policies use one rule per tool | High (verified) |
| PObserve paths | Under Docker the specs dir in `FACTORY_POBSERVE_CMD` must be inside the worktree mount | High (documented) |
| Regeneration scope | Dependents of a re-run task are not re-run; only integration verify catches a broken dependent | Medium |
| Rerun fidelity | `rerun` does not replay dependency tasks; `--base` must carry their work | Medium |
| Verify cost | VerifyRunner starts a container per call under Docker: slow | Medium |

## Security Risks

> Only populated when `/explore-codebase --security` has been run.

| Severity | OWASP Category | File | Pattern | Suggested Fix |
|----------|---------------|------|---------|--------------|
