# Reference

Status, code layout, interfaces with designc and design decisions. Back to the [README](../README.md).

## Status

Tests: `dotnet run --project tests/Factory.Core.Tests` (Core) and `dotnet test tests/Factory.Integration.Tests` (Integration); run both and read the totals they print. Opt-in suites (live model, Langfuse, GitHub, Docker, PObserve) are off unless their `FACTORY_LIVE_*` / `FACTORY_TEST_DOCKER` variable is set. Nothing paid runs without you asking; no live Jira, UX-judge, diagnosis, repro or Playwright-CLI-with-a-model run has been made yet.

| Area | Where | State |
|---|---|---|
| Rules: paths, plan validation, dispatch, task state, merge tiers, regeneration | `Factory.Core` (F#) | Built, tested |
| MAF workflow, teams, sandbox, verify, quality gates (mutation, coverage, fitness, UI guard) | `Factory.S2`, `Factory.Harness`, `Factory.Quality.*` | Built, tested; run live on real models |
| Work intake: work items, WIP/dependency/conflict/budget scheduler, digest, S3 metrics | `Core/Work.fs`, `Scheduler.fs`, `Board.fs`, `Digest.fs`, `Metrics.fs` | Built; a person still pulls (`item_pulled` is human-only). The digest lists `item_budget` rows under Waiting, as designc does |
| Per-run registry streams and single-writer fold | `Harness/Registry/RunLedgerStream`, `LedgerFold` | Built |
| UI acceptance: frozen spec hash check, Playwright run, `ui_acceptance_failed`, repair runs, bug intake, token lint | `Core/UiAcceptance.fs`, `VerifyRunner`, `S2/Repair.cs`, `BugIntake` | Built |
| Unproven criteria: a case with no assertion is refused before any model call (exit 4); a skipped test is never a pass; an all-skipped run or an all-unproven p2p row is outcome `unproven` | `Core/AcceptanceChecks.fs`, `Core/TestCounts.fs`, `AcceptanceChecksReader`, `PlaywrightReport.Counts`, `VerifyRunner` | Built |
| "Still works": a frozen test that passed on the base and at the end is labelled; a criterion proved only by those is named; baseline unknown is said once; never blocks | `Core/StillWorks.fs`, `AcceptanceBaseline`, `PlaywrightReport.Tests`, `StillWorksRows` | Built |
| Item budget: measure, report, and refuse a new run when exceeded | `Core/ItemBudget.fs`, `ItemBudgetReport` | Built |
| Freeze-time UX review and `item_judge` (gradient, never decides Done) | `Core/UxReview.fs`, `UxReviewRunner`, `ItemJudgeReport` | Built; paid, opt-in |
| Jira mirror (one-way, drift flagged not overwritten; REST and snapshot) | `Core/JiraMirror.fs`, `JiraMirrorReport`, `JiraRestClient` | Built; stub-tested only. `--comment` (with `--apply`) posts gate evidence as a Cloud v3 comment; Jira Cloud only, no Data Center variant |
| Router task spec: risk and data class from the handover requirement (`requirement_risk`, `requirement_data_class`), else element max and config | `Core/Router.fs`, `Json.parseHandover`, `DesigncHandoverReader` | Built; designc writes the keys, and a handover without them falls back to the old behaviour |
| C# contract codegen (R5a): NSwag DTOs, server interface and client from the pinned OpenAPI, before the planner | `Core/Codegen.fs`, `S2/Codegen/`, `CodegenPolicyFile` | Built, tested with a fake generator; the real NSwag runs in the opt-in `CodegenDocker` case (needs the runner image rebuilt) |
| Skeleton handlers with marked gaps (slice 4b, `codegen.skeletons: on`): gap file per served-operation file and consumed event, `AddGeneratedHandlers()`, `skeleton_gaps` check | `Core/Skeletons.fs`, `S2/Codegen/SkeletonSeed.cs`, `S2/Teams/SkeletonGate.cs` | Built and tested (interface shape from NSwag output; real NSwag not run in CI) |
| Factory evals | `docs/evals/` | Reference copies only; the suite lives on the work VM |

S2 conforms to Designc's published
contracts (`ledger_schema.json`, `elements.json` /1, /2 and /3, the work-file format) and never edits them; the copies
under `tests/Factory.Integration.Tests/Fixtures/designc/` are contract-tested.

## Layout

```
src/Factory.Core/        F#: the rules. No dependencies beyond FSharp.Core.
  Paths.fs               PathPattern: safe globs; match, overlap (errs toward "may overlap"), containment (errs toward "not inside")
  Domain.fs              handover, plan and verify types
  PlanValidator.fs       17 rules; ValidatedPlan can only be created here
  Dispatcher.fs          overlapping writes → teams; cycles between teams → merged; team DAG → waves
  TaskState.fs           task lifecycle + budgets; Passed requires PassedEvidence; replay from ledger
  Merge.fs               merge tiers, hard blocks (scope leak, protected path, manual check), enforcement mode
  Json.fs                plan / handover / dispatch / task-event codecs (collects every error)
  Interop.fs             C#-friendly facade: Core.*
tests/Factory.Core.Tests dependency-free test runner (`dotnet run`); port to xUnit when convenient
src/Factory.Harness/     C#: shared by all agent hosts
  FactoryAgents.cs       every agent built here: gateway client + policy/ledger middleware per tool call
  ScopedWorkspace.cs     agent tools; refuses writes outside the task's `writes` itself
  ToolPolicy.cs          IToolPolicy + role allow-list (in-code double)
  Governance/AcsToolPolicy.cs  IToolPolicy over AGT's PolicyEngine; one policies/s2/<role>.yaml per role
  Configurator.cs        IConfigurator + heuristic default (Jev / an HTTP router slot in behind it)
  Ledger.cs              LedgerEvent, ILedger, JSONL implementation
  ProcessRunner.cs       shell commands with timeouts and process-tree kill
src/Factory.S2/          C#: the MAF workflow
  Workflow.cs            graph (S2Workflow) and host (WorkflowHost), the MAF run-time surface
  Executors/             Planner, PlanValidator, Dispatcher, Waves, IntegrationVerify, Merge, Finalize
  Teams/TeamRunner.cs    per-team loop: configure → plan/act/escalate → scope check → verify
  Teams/Briefs.cs        turn briefs, rebuilt from plan + handover + ledger every turn
  Git/GitWorkspace.cs    integration branch, one worktree per team, serialised idempotent merges
  Verify/VerifyRunner.cs verify blocks; cleanup always runs; a failed cleanup counts as a failure
  Integrations.cs        GitHub (gh CLI) / Azure DevOps (az CLI) / dry-run PRs; console human channel
  KitCommand.cs          `factory-s2 kit add|status`: copies kit/ into an app's ui-contract/preview/
kit/                     the UI preview kit Factory ships (ui-contract/preview/*, VERSION, MANIFEST.sha256); see ui-contract-verify.md "Preview kit"
prompts/                 planner, task-planner and executor system prompts (reviewed like code)
schemas/                 plan and handover JSON Schemas
sql/ledger.sql           Postgres ledger + System 3 starter views
examples/fares-v3/     Booking lost-update handover and a valid plan
```

**`quality.fileSize`** (`off`, `report` or `block`, default `block`) and **`quality.maxFileLines`** (default 1000) set the file-size ratchet. A source or test file (.cs .fs .ts .tsx .js and the like) a task changes may not cross the limit when it was at or under it at the integration branch, and a file already over it may not grow; a new file over it fails. A rename keeps the old file's size as its baseline. Generated files (the generated list and marker), lock files, `node_modules`, `vendor`, build output and fixtures are not measured. The task brief tells the agent the limit and lists in-scope files near or over it; a block message names the file, its lines, the limit and its size at base and says to move a cohesive part into its own file beside it. The keys override the `FACTORY_FILE_SIZE_MODE` and `FACTORY_MAX_FILE_LINES` settings (`factory-s2 setup --section file-size`, `config show`, `config set`, `doctor`). A split needs a write path that covers a sibling file, so the plan check refuses, before any model call, a task that writes one exact-path file at 90% of the limit or more with no write path of the same kind (`writes` or `testWrites`) for a new file beside it (`<folder>/split-part.<ext>` or `<Stem>Part.<ext>`); the planner is told to use a folder or stem glob inside the same code area. A name is never a way round the limit: a file in a folder called `vendor`, `fixtures`, `generated` or the like, or named `.d.ts` or `.g.cs`, is exempt only when it was already there under that name at base; a file the task creates or moves there is measured.

**`quality.depth`** (`off` or `report`, default `report`; `block` is refused with "depth is report-only"), **`quality.depthRatio`** (default 8) and **`quality.depthMinSurface`** (default 5) set the module-depth report, which watches for shallow modules (many thin wrappers, little hidden behind a wide interface) so the complexity and file-size ratchets cannot be passed by cutting a deep module into pass-throughs. For each C# file the task wrote it measures the public surface (public members), the body lines (non-blank, non-comment) and the pass-through methods (the whole body is one call, or a `return`/expression body of one, whose arguments are exactly the method's own parameters, possibly reordered; a literal, a computed argument, `this`, a second statement or a lambda makes it real logic). A file is flagged when it has two or more pass-throughs (or one, when the file is also shallow by ratio), when it has at least `depthMinSurface` public members and fewer than `depthRatio` body lines per public member, or when 60% or more of its methods are pass-throughs. Members of interfaces and records (including positional record parameters, counted as public properties) are never judged by the ratio: an interface is a contract and a record is a data shape, so they have no hidden implementation to measure and would only add noise; they still count in the public surface. It is ratcheted like the file-size rule against the integration branch: a file flagged at base and no worse is listed apart as debt, and only a new or worsened one appears as a finding in the PR's "Quality findings" section (stage `depth`). Test files are not judged. It never blocks and makes no model call; the thresholds are heuristics and are calibrated on real repos.

**`quality.allowList`** (in the quality policy file) sets the mode of the design allow-list check
(an added project reference, cross-assembly type use or TS import between two design elements the
model does not allow). It is `report` or `block`, applying to every repo, or a map of repo name to
mode (`{Api: block, Ui: report}`); repos not named, and an unset key, inherit `quality.mode`.
Hand-written `forbid`/`forbidNamespaces` rules are unaffected. A repo name no element uses
rejects the run at start. A violation logs an `allow_list` verify row (`reported` or `blocked`)
and the message names the missing relationship `From → To`.

## Interfaces with designc

- **`dependencies.json`** (`designc.handover.dependencies/1`, pinned at designc `9867f4f` in
  `contracts.lock.json`): optional; `{elements:[{element, code, repo?, allows}]}` is the allow list
  the check above judges against, validated against `elements.json` on load. Without it the allow
  list comes from the model's relationships.
- **`relationships.json`** (`designc.handover.relationships/1`, schema and example pinned in
  `tests/Factory.Integration.Tests/Fixtures/designc/`): optional; `{relationships:[{from, to, label, properties}]}`
  holds the carried `d.*` values of each drawn arrow with at least one coded end (retry, timeout, delivery...). Ends are
  checked against every element of `elements.json` (an external end is allowed); an unfrozen file, another schema, an
  unknown end or an entry with no properties is refused, and unknown `d.*` names are carried. It becomes
  `Handover.RelationshipDesigns` (`relationshipDesigns` in the frozen JSON, written only when not empty) and feeds only
  the task brief's "Relationships the design has already decided" section (after the bound decisions) and the planner's
  package. It never changes the allowed edges. Without it, briefs are byte-identical to before.
- **`events`** in `handover.yaml` (optional): `events.json`, `designc.handover.events/1`, every event on an in-scope arrow with its
  payload resolved (named value-object definitions, `oneOf` values, refs). The file must be frozen, carry that schema, name only
  elements of `elements.json` and carry the version of the event's interfaces there; otherwise it is refused. It becomes
  `Handover.EventContracts` (`eventContracts` in the frozen JSON, written only when not empty) and is the input of the event
  codegen in [target-repo.md](target-repo.md). Without it nothing changes and briefs are byte-identical.
- **`change` and `units`** in `handover.yaml` (a change handover; both optional, older handovers have neither and
  read as before): `change: <name>` (`[a-z0-9-]+`) plus `units: [{id, kind: requirement|item, order, jira?,
  requirements?, elements?, in_scope?, touches?}]`, with unique ids and unique orders from 1. `work_item` stays the
  one-unit case; readers that want one item take the first unit's id. The plan validator tags each task with a unit
  (a unit that `touches` the task's element, else `elements`, else `in_scope`; the earliest unit wins a tie; a task no unit
  claims is refused) and makes unit N's tasks depend on unit N-1's last task, so the units build strictly in order and
  no wave holds two units. The integration branch is `change/<name>` (otherwise `factory/<run>/integration`), each
  commit carries a `factory-unit: <id>` trailer, a `unit_gate` ledger row (run ledger only, not projected to designc) is
  written when a unit's tasks end, and the PR is titled `[factory] change/<name>: N units` with a table of unit, Jira,
  gates and outcome. When a unit's gates fail the run ends as a `checkpoint` (exit 3, no PR opened): the unit, its findings and the next
  step ("fix the design on change/<id>, re-send, approve the new head on the PR, then re-run with --run-id <id>"). A unit that failed because a task stalled ("not making progress") says instead that the
  pipeline stalled, the design does not need to change, and to start again with a new run id. A unit that failed because a task used up its turns or verify attempts says instead to re-run with the same run id and a higher `FACTORY_MAX_TURNS` or `FACTORY_MAX_VERIFY_ATTEMPTS`; `explain` gives the same advice (cause `turn_budget` or `verify_budget`).
  There is no ship-without: earlier units stay on the branch and a resume under the re-approved design builds the rest.
  A resume asks the PR host again. If the PR head moved and is approved (S2), the run is re-pinned to S2, the handover
  is re-read from it, a `registry_reapproved {from, to}` row is written and the full check of every built unit runs before
  the next unit (a failure is another checkpoint). If the registry's main has moved past the approved commit (before the
  code PR opens, and on resume) the run ends as `checkpoint_drift`, naming the new commits on main.
  Paired merge: once the code PR is approved and completed (pinned at the head the Factory built), the registry PR is completed
  pinned at S, after a drift check and an approval check right before it. The `merged` ledger row carries `code {pr, head}` and
  `registry {pr, commit}`. A refusal parks as `registry_merge_refused` (PR, S and the host's reason) and drift as `checkpoint_drift`;
  a re-run with `--run-id` then only completes the registry PR (a `code_merged` row says the code is done; it is projected into the registry pipeline stream with the code PR, registry PR and approved commit, and a checkpoint's kind and failed unit ride on the registry `run_ended` as `checkpoint`). The run start row records the `run` command line (`resume.args`, with `--run-id <id>` added if you passed none, and any option named like a token, key, secret or password dropped with its value) and projects it onto the registry `run_started`, so designc shows the whole resume command. Host auto-merge is refused for a change run (`auto_merge_refused`).
  If the process died after the host merged the code PR, the re-run finds the PR url in the run's `merge` row, sees the host say it is completed and writes `code_merged` itself. If the design was re-pinned to a new S2 after the code merged, the full check runs against S2 on a fresh checkout of code main before the registry PR is completed; a failure parks as `checkpoint` (code merged, registry not, fix in a follow-up change).
  The stored plan is kept on a re-approved resume (built tasks are never re-planned): it is re-stamped with the new handover digest and the digests go in the `registry_reapproved` row; a task whose element the design dropped, or any validator error, ends the run as a `checkpoint` ("the design change needs a re-plan: ...").
- **`handover.json`** (`schemas/handover.schema.json`):
  - each element needs `codeAreas` and `risk`, which means `d.code` and `d.risk` on the elements
    in the model;
  - `d.code` patterns mean what `PathPattern` means, and designc checks them before the freeze
    (DC000 for a pattern `create` rejects or a missing `d.risk`, DC009 for areas that `mayOverlap`
    or nest). designc owns the cases in its `docs/path-patterns.json`; the copy in
    `tests/Factory.Integration.Tests/Fixtures/designc/` runs against `PathPattern` here
    (`DesigncPathPatternContractTests`). Change the meaning on both sides and the fixture together;
  - decisions carry their `checks`;
  - CI and pipeline config is protected by the Factory itself whatever the handover lists (`PathPattern.builtInProtected`: `.github/workflows/**`, `.github/actions/**`, `azure-pipelines*.yml`, `.azure-pipelines/**`, `.gitlab-ci.yml`, `Jenkinsfile`, `.circleci/**`, `scripts/verify/**`, `scripts/selfcheck*`); a handover can only add to it. Enforced on agent writes, plan validation and the final diff.
  - `protectedPaths` must include the verify scripts, so the agents can run them but never edit
    them.
- **Needs-decision** payload: `BlockedTask` / `NeedsDecisionResponse` in `Messages.cs`. An
  answer binds a new decision id or abandons the task.
  - An agent raises a question with at least two options (`id` A, B…, `summary`, `consequence`) and
    an optional `recommended` id; `raise_needs_decision` refuses anything less.
  - The registry `needs_decision` row carries them in `payload.options` / `payload.recommended`.
  - designc answers with `payload.option` (the chosen id) and/or `payload.note` on
    `needs_decision_resolved`. An id that was never offered answers nothing: the run stays parked
    and the ledger records `resolution_rejected`.
  - The PR body lists the questions answered during the run under "Questions answered during the run" (id, question, chosen option, note, who answered; at most 20, one escaped short line each), apart from the design's "Decisions". Only questions this run's ledger shows as resolved appear; with none, the heading is absent (`AnsweredQuestions.cs`).
- **Ledger kinds** (`LedgerKinds`) and the `task` event payload (`Json.encodeTaskEvent`). System 3
  queries depend on these.

## Design decisions

- **The team loop is a plain loop over the F# state machine, not a nested MAF workflow.** There
  are three reasons. The number of teams is only known after dispatch. MAF runs executors in
  supersteps with a barrier between them, so a slow team would hold up the others. And the
  ledger already makes the loop resumable. MAF still owns the outer flow and the human-in-the-loop
  ports.
- **Resuming reruns the idempotent executors against the same run id.** Each executor re-reads
  the plan and replays the ledger, rather than depending on MAF checkpoints, and every resume
  re-validates the plan.
- **Each turn gets a fresh brief, never a chat history.** The approach note, the previous verify
  failures and any newly bound decision are carried between turns through the ledger.
  After a restart `Teams/ResumeContext` rebuilds the failure text, the last-verify flag and the
  designer's decision note from the task's ledger rows (a `decision_bound` row in the run ledger
  holds the note; it is not projected to designc). Not recovered: the done declaration, the stall
  counters and mutant verdicts, which start fresh.
- **A review fix keeps one verify attempt.** When review sends a task back to the test author or
  the implementer, its verify attempts are capped at `MaxVerifyAttempts - 1`, so the fix can always
  be verified at least once.
- **Signals come through tools, not free text.** `declare_done` and `raise_needs_decision` are
  tool calls, so they are governed and logged like any other call. The planner's plan is too:
  `submit_plan` takes the plan schema as its input schema and answers with the validator's errors,
  so the planner fixes a rejected plan within the same turn.
- **Scope is enforced three times:**
  - the workspace tools refuse writes outside the task's paths;
  - a git check after every turn reverts out-of-scope changes and logs a `scope_violation`;
  - a changed file outside the declared writes, or under a protected path, blocks the merge in every mode.
  - a worktree's `.git` link must point at its own entry under the repo's `worktrees/` folder, and that entry must link back; a task that repoints it fails the scope check instead of reaching another checkout.
- **Self-seeded verify steps get `FACTORY_VERIFY_NS`,** so seeded data never collides between
  runs or attempts.
- **The only change to the task-state DU is `Ready of Progress`.** The Queued state
  becomes `Ready {0;0}`, so that turn and verify budgets survive escalation and resume.

## Stopping a run

`factory-s2 stop <run-id> [--pause]` is the one way to stop a run from outside. It never signals or kills a process.

| File in `.factory/runs/<id>/` | Written by | Content |
|---|---|---|
| `stop-request.json` | `stop` | `{"action": "cancel" or "pause", "at": "<UTC>", "by": "factory-s2 stop"}`. The running run polls for it every second (fixed, not a setting). A pause never replaces a cancel. The run removes it when it ends, and a new attempt ignores one left by an earlier attempt. |
| `process.json` | the run, at start | `{"pid": n, "started": "<UTC start time of that process>", "host": "<machine name>"}` |

Cancel: the existing cancellation path (Ctrl+C is the same). The model call and every child process (test commands, containers) are killed, the end is recorded as `cancelled` under the same run id, and the run resumes as before. A terminal that closes (SIGHUP) and SIGTERM do the same where the OS gives the process time. A cancel that arrives during a merge (a team into integration, or the pull request) is held until the merge is whole, whichever way it came (`stop`, SIGTERM, a closed terminal, a first Ctrl+C); only a second Ctrl+C in the run's own terminal forces it. Once the held cancel can fire, two cases differ: if the merge step ended with the run's final result (for example `ready_for_review`, or a merge that failed), that result stands and the cancel is dropped with one line saying the run had already finished; if it ended by asking a person to approve, the run is cancelled as asked. A stop that arrives during Finalize cannot replace the result either. `factory-s2 run` ignores write errors on a closed terminal, so a hangup still ends the run as `cancelled`.

Pause: the run starts no new task (checked before each task, each wave and the integration verify), tasks already running finish, then it ends. Ledger, for the project that reads it:
- run ledger row `run_paused` (stage `run_control`, outcome `paused`, payload `{"resume": "<resume command>", "next": "<text>"}`), once per attempt, not mirrored into the registry;
- the attempt's end is the usual `run` row with status `parked`, detail "paused by you, resume with ...", so the registry shows `parked`;
- `explain` reports cause `paused`: "The run was paused by you, resume with <command>."; its timeline shows "paused by you (factory-s2 stop --pause)".
Resume is the normal one (`--run-id <id>`): the stored plan and the ledger replay skip finished work.

A cancelled run's end is the usual `run_aborted` row, status `cancelled`, `result.json` status `cancelled`.

Dead run: when the request would go nowhere, `stop` checks the run's `run.lock` (the OS frees it when the process dies, however it dies) and `process.json` (the same pid with a different start time is another process). Process gone: it records the end as `cancelled` and says "Run X is not running any more. Recorded it as cancelled." Process alive: it writes the request. Another machine, or no evidence either way: it says it cannot tell and changes nothing.

Stopping during planning (before a plan is stored) is a plain cancel.
