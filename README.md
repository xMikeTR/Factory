# factory-s2: coding pipeline

System 2 of the design-to-code factory. It takes a **frozen handover** from System 1 (Designc) and turns it into merged code. Every step it takes is recorded in a ledger, so System 3 can learn from it.

The rule behind every feature: **agents propose, deterministic code and humans decide.** Only two places call a model: the planner, and the turn loop inside each team. Plan validation, dispatch, task state, merge rules and gates are plain code, and the parts that must be correct are written in F#.

New here? Open [docs/guide.html](docs/guide.html) for a walkthrough. [ARCHITECTURE.md](ARCHITECTURE.md) is the living map (container and module diagrams, high-centrality modules, dated change log). Eval method and contract: [docs/evals/](docs/evals/).

## Contents

- [How a run works](#how-a-run-works)
- [Quick start](#quick-start): see it work in two commands, no model needed
- [Set up](#set-up): the wizard, `config`, `doctor` (start here for a real run)
- [Configure a real run](#configure-a-real-run): the reference tables for providers, routing, budget, contracts
- [Run it](#run-it), then [what is left behind](#new-projects-and-run-results)
- [Selfcheck](#selfcheck-local-ci): the checks CI would run, on a commit, locally
- [Commands](#commands), [Jira mirror](#jira-mirror), [status](#status), [layout of the code](#layout)
- [Interfaces with designc](#interfaces-with-designc), [design decisions](#design-decisions)

## How a run works

```
handover.json ─► Planner ⇄ PlanValidator ─► Dispatcher ⇄ Waves ⇄ [needs-decision → System 1]
                                                │
                                   IntegrationVerify ─► Merge ⇄ [merge-approval]
```

| Step | What happens | Who decides |
|---|---|---|
| **Plan** | The planner drafts tasks from the handover: which elements, which files each may write, what to verify | A model proposes; `PlanValidator` (17 rules) accepts it or sends the errors back in the same turn |
| **Dispatch** | Tasks whose writes overlap share a team; teams are ordered into waves that run in parallel | Plain code (`Dispatcher.fs`) |
| **Team loop** | Each team plans, acts, checks scope, then runs verify, with a fresh brief each turn | A model acts; the scope check and verify decide. A question it can't answer becomes a *needs-decision* for System 1 |
| **Integration verify** | The whole suite, PObserve and the frozen acceptance specs run on the integrated branch | Plain code |
| **Merge** | A PR is opened. By policy it stops at review, merges on green, or asks for approvals | The merge policy and a human; the factory never merges in review mode |
| **Close** | You record the merge; S2 re-checks the merged commit and closes the handover in the registry | Plain code |

Work arrives as **work items** from Designc. A person pulls an item (`item_pulled` is human-only); S2 never starts one by itself.

## Quick start

No agents or network needed:

```bash
# 1. The rules, tested
dotnet run --project tests/Factory.Core.Tests            # all passed

# 2. Validate and dispatch the example handover
dotnet run --project src/Factory.S2 -- validate --handover examples/fares-v3/handover.json --plan examples/fares-v3/plan.json
dotnet run --project src/Factory.S2 -- dispatch --handover examples/fares-v3/handover.json --plan examples/fares-v3/plan.json
#   wave 0: team-T-001 [T-001, T-004]      (both write under src/Bookings.Data)
#   wave 1: team-T-002 [T-002], team-T-003 [T-003]   (parallel)
```

## Install the command

The `factory-s2 ...` commands below need a `factory-s2` on your PATH. Install a small wrapper that runs this clone from source (so `git pull` updates it):

```bash
bash scripts/install.sh        # writes ~/.local/bin/factory-s2 ($XDG_BIN_HOME, or --bin-dir <dir>); safe to re-run
```

On Windows (PowerShell), it writes `factory-s2.cmd` to `%LOCALAPPDATA%\Programs\factory-s2` (or `-BinDir <dir>`), adds that folder to your user PATH if needed, and asks you to open a new terminal:

```powershell
powershell -ExecutionPolicy Bypass -File scripts\install.ps1
```

On Windows the container sandbox needs podman (and its machine): after installing, run `factory-s2 setup --section sandbox` (see Sandbox). Windows is untested until its first real run.

It prints the `export PATH=...` line for `~/.profile` if the directory is not on your PATH. Without installing, run any command as `dotnet run --project src/Factory.S2 -- <cmd>` (Windows: `dotnet run --project src\Factory.S2 -- <cmd>`) from the repo root, for example `-- setup`. The config file is `~/.config/factory/factory.json` on every OS (on Windows `%USERPROFILE%\.config\factory\factory.json`); Application Default Credentials on Windows are looked up in `%APPDATA%\gcloud`.

## Set up

For a real run, do not read the env tables first. Run the wizard, then the check:

```bash
factory-s2 setup     # one question at a time, Enter accepts the [default]
factory-s2 doctor    # checks it; each problem is one line plus the exact fix
```

`setup` asks for the provider (`vertex` is the default when Application Default Credentials are found), the Vertex project
(from `gcloud config get-value project` when gcloud is installed) and region, the three model tiers, and the reviewer
(`another` family: a Gemini id, whose family the Factory infers on Vertex, or `same` family: `FACTORY_REVIEWER_SAME_FAMILY=allow`,
dry-run merges only). It shows the change as a diff against the current file and asks before writing. It makes no model call
unless you answer yes to "Test the connection now? (makes one small paid call)" (the default is no).

| Where | What |
|---|---|
| `~/.config/factory/factory.json` (`FACTORY_CONFIG` moves it), mode 600 | `{ "kind": "factory.config/1", "env": { "FACTORY_PROVIDER": "vertex", ... }, "profiles": { ... } }` |
| Precedence | a real environment variable, then the file, then the built-in default. The file only fills in FACTORY_* variables that are unset, at start-up |
| Secrets | never in the file. `FACTORY_GATEWAY_KEY`, `FACTORY_REVIEWER_GATEWAY_KEY`, `ANTHROPIC_API_KEY`, `FACTORY_FEATURES_TOKEN` and any name with `KEY`, `TOKEN` or `SECRET` are refused by `config set`; the wizard prints the `export` line for `~/.profile` instead |

```bash
factory-s2 config show                       # every setting with a value and its source (env / file / default); secrets only as set / unset
factory-s2 config set FACTORY_VERTEX_REGION europe-west1   # unknown names are refused with the closest match; enum values are checked
factory-s2 config unset FACTORY_VERTEX_REGION
factory-s2 doctor                            # exit 0 all fine, 1 problems; never makes a model call
```

`doctor` runs the Factory's own start-up validation (provider, Vertex project, key, reviewer independence) on the effective
configuration, and checks Application Default Credentials, `FACTORY_DESIGNC_DIR` (has `scripts/feature-run.js`), `node` on the PATH and
the container engine the sandbox needs.

### Run profiles for `features`

`features` needs the same eight options every run. Save them once per app:

```bash
factory-s2 setup profile portal        # registry, repo, designc dir, start commands, base URL, API base URL, auth file, API scope, extra --param
factory-s2 config show --profile portal
factory-s2 features --profile portal [--feature id] [--item W-1]
```

The profile fills in every option you do not give; the command line wins, and `--param`s merge per name (the command line wins).
The auth file (an absolute path, which must exist) and the scope are forwarded as `--param auth=` and `--param apiScope=`.
With both set and `FACTORY_FEATURES_TOKEN` unset, the Factory runs `node <designc>/scripts/auth-save.js token --base-url <base> --file <auth> --api-scope <scope>`
just before the run and keeps its output in memory only: no token to export by hand. If that fails the run is `could_not_run` (exit 3) with auth-save's reason.
A profile holds paths and URLs only; a `--param` whose name looks like a secret is refused.

Scripts and CI skip the questions with flags: `factory-s2 setup --provider vertex --project <p> [--region global] [--gateway-url <u>] [--gateway-timeout <seconds>] [--model-frontier m] [--model-standard m] [--model-small m] [--reviewer-model <gemini id> | --reviewer-same-family] --yes`.
The same command also sets up the sandbox, the contracts check and Langfuse tracing (asked after the models; answer `y`). Re-run one part with `factory-s2 setup --section models|sandbox|contracts|pobserve|langfuse` (flags: `--sandbox`, `--section sandbox` also offers docker as the container engine when podman is missing, `--contracts`, `--pobserve-logs` (asked only when named; `factory-s2 doctor` names the folder in use), `--langfuse-host`, `--capture-content`). Langfuse keys are secrets: the wizard prints the `export` lines and never stores them. The config file is `$FACTORY_CONFIG`, else `$XDG_CONFIG_HOME/factory/factory.json`, else `~/.config/factory/factory.json`. The old `scripts/setup-wizard.sh` and its `~/.config/factory-s2/env` file are gone; nothing in the code read that file.

## Configure a real run

The reference for what `factory-s2 setup` writes. A real run needs a model. Pick one provider:

| Provider | Set | Notes |
|---|---|---|
| Any OpenAI-compatible gateway | `FACTORY_GATEWAY_URL=https://<gateway>/v1`, `FACTORY_GATEWAY_KEY`, and `FACTORY_MODEL_FRONTIER`, `_STANDARD`, `_SMALL` (aliases) | The default. `FACTORY_GATEWAY_TIMEOUT_SEC` (default 100) is how long one model call may take; raise it for a slow local model such as Ollama on CPU. A configured reviewer inherits it unless `FACTORY_REVIEWER_GATEWAY_TIMEOUT_SEC` is set |
| Anthropic (native client) | `FACTORY_PROVIDER=anthropic`, `ANTHROPIC_API_KEY` | Public API unless `FACTORY_GATEWAY_URL` is set. Models default to `claude-opus-5-5`, `claude-sonnet-5-5`, `claude-haiku-4-5` |
| Claude on Vertex AI | `FACTORY_PROVIDER=vertex`, `FACTORY_VERTEX_PROJECT`, optional `FACTORY_VERTEX_REGION` (default `global`) | gcloud Application Default Credentials: no key, no gateway. `claude-*` models use the Anthropic client; others (e.g. `google/gemini-2.5-pro`) use Vertex's OpenAI-compatible endpoint, so the reviewer can be a Gemini on the same login |
| Claude subscription (local `claude` CLI) | `FACTORY_PROVIDER=claude-code`, then `claude login` once | No key, no gateway. Each model call is one `claude -p` process with its own tools off; the factory's tools are offered as text and parsed back from a JSON reply. `ANTHROPIC_API_KEY` is removed from the child so it cannot override the login. The call also passes `--strict-mcp-config` and `--safe-mode`, so your own MCP servers, plugins, hooks and CLAUDE.md are not loaded into every call (an older CLI without them fails with a message naming the flag; run `claude update`). A reply that offered tools but called none is logged as a `model_text` row (first 500 characters) in the run ledger. If the model answers with XML-style calls (`<invoke name=..><parameter name=..>`) instead of the JSON, they are read too (JSON wins; only offered tools; a call quoted in a ``` fence within other text (a reply that is only one fenced block gets the retry instead), followed by prose, or with a value that contains tag text is not run), and a reply that tried to call a tool but cannot be read gets one corrective retry (logged as a `model_text` row, outcome `unreadable`). It is the same Claude family, so the reviewer needs `FACTORY_REVIEWER_SAME_FAMILY=allow` with dry-run merges |

**Reviewer and QA run on a different model family.** Set `FACTORY_REVIEWER_PROVIDER` / `_GATEWAY_URL` / `_GATEWAY_KEY` / `_MODEL_*`, and declare `FACTORY_MODEL_FAMILY` and `FACTORY_REVIEWER_MODEL_FAMILY` (on Vertex a `gemini*` or `google/*` model is family `google` and `claude*` is `anthropic` without declaring; a declared family wins); start-up refuses otherwise. With one provider only, set `FACTORY_REVIEWER_SAME_FAMILY=allow`: dry-run merges only (not `--github`), and those reviews are stamped same-family. To keep a real registry host for approval while code PRs stay local, set `FACTORY_CODE_PRS=local` (`host` is the default): `--github`/`--azdo` then only reads registry approval, code PRs are dry-run under `.factory/runs/<id>/`, and the same rule applies unchanged. `config show` and `doctor` print the value and its source.

### Per-task model routing (Vertex and ADC only)

`FACTORY_ROUTING=catalog` turns it on (default `env`: the `FACTORY_MODEL_*` variables above, unchanged).

- **Catalog:** `catalog/models.yaml` (override with `FACTORY_CATALOG=<path>`), one row per model: id, modelName, tier (small|standard|frontier), family, capabilities, window, approvedFor, price, prior. Swap or add models there (the Gemini rows are commented in the file); nothing else names a model.
- **Policy:** the `routing:` section of `<repo>/.factory/policy.yaml` (min tier per risk, size buckets, data class). Missing means defaults. Keys: `canaryShare` (0.05: share of pairs whose Standard entry is the Frontier model), `halfLifeDays` (30), `learnReviewer` (false), `minSamplesForCell` (5: below this many samples in a model, role, repo and size cell, the pass rate is pooled across repos and sizes for that model and role; token means stay per cell).
- **Routing is logged:** each (task, role) is routed once at run start and logged as a `route` ledger row; a resumed run keeps the ladders its route rows recorded.
- **Risk and data class** come from the handover requirement (`requirement_risk`, `requirement_data_class`) when present, else the highest element risk and the policy's data class. Designc writes both keys from the frozen requirements' `risk` and `data_class` (highest risk wins, first data class wins); a handover frozen before that has neither, and the fallback applies.
- **Learning:** the router learns from the run ledger (one file per run, `<state dir>/ledger.runs/<run id>.jsonl`; an older `ledger.jsonl` is still read): each verify result credits the model of the act turn before it, decayed by age. See it with `factory-s2 router-stats --repo . [--role implementer] [--json]` (cache `<state dir>/router-stats.json`, rebuilt whenever the ledger changes).
- **Prices must be real** for cost to steer routing: rows priced 0 tie, and the first row in the file wins.

### Prices, spend and budget

Explain a run: `factory-s2 explain [run-id] [--repo <dir>] [--save] [--json]` reads only the run's ledger and run folder (no model, network or docker) and prints the outcome in plain words and where it stopped (stage, unit, task), why (fixed rules over the ledger rows; "cause not recognised" with the last rows when none fits), what to do next, a compact per-task timeline and the raw file paths. With no run id it explains the latest run in the repo and says so. `--save` writes `explain.md` into `.factory/runs/<id>/` and prints the path; `--json` prints the same result as JSON (`version`, `cause`, `fix_in`, `summary`, `task`, `evidence`, `next`, `timeline`, `files`). It works on runs still in progress and on a ledger whose last line was cut. A run that ends failed, parked or cancelled prints `To see why: factory-s2 explain <id>` (with `--repo <path>` when the repo is not the current directory), and the registry `run_ended` row carries the same result as `payload.explanation` (capped at about 6 KB, no absolute paths, holdout checks as pass/fail only; building it never changes the run's outcome).

Vendor-neutral import (`schemas/budget-import.schema.json`): `factory-s2 budget-import --repo . --prices prices.csv --spend spend.csv` (CSV or JSON). Imported prices replace catalog placeholders by model name (`router-stats` names the models still on a placeholder), and turn rows then carry `cost`.

`policy.yaml` `budget:` takes `itemCost`, `userMonthlyCost`, `softAt` (0.8), `downgradeAt` (0.9), `maxImportAgeDays` (2) and `currency`:

| State | Effect |
|---|---|
| Soft | Warns |
| Downgrade | Caps every ladder at Standard |
| Blocked | Refuses a new run (exit 4) |

A missing or stale spend import counts as Soft when `userMonthlyCost` is set. The worse of the item and user states wins.

### Agent contracts

A handover frozen with compiled contracts (designc `contracts/`) lists them. `FACTORY_CONTRACTS=warn` (default) names agents with none, `require` refuses to start, `off` ignores. S2 reads and checks them only; enforcing the policy at run time is not built yet.

## Run it

```bash
dotnet run --project src/Factory.S2 -- run --handover <registry>/handovers/fares-v3/handover.json \
    --repo <target repo> --registry <registry repo> [--base main] [--github | --azdo] [--run-id <id to resume>]
```

Without `--github` or `--azdo`, the PR is written to `.factory/runs/<id>/`.

A change handover directory (`handover.yaml` names a `change`) builds only from an approved registry commit. designc sends a change
as a registry PR and its `change_sent` row names the PR and the pushed commit S. Before the run starts the Factory asks the PR host
(`--azdo` or `--github`, bound to the registry repo) whether S is still the PR head and the PR is approved at S (Azure DevOps: the
branch policies; GitHub: an `/approve <sha>` from `Merge.approvals`). It refuses with `registry_not_pushed`, `registry_head_moved`
(naming both commits) or `registry_not_approved`. It also refuses a registry PR that is already merged or completed
(`registry_pr_merged`), closed or abandoned (`registry_pr_closed`) or has auto-merge (GitHub) / auto-complete (Azure DevOps) set
(`registry_pr_auto_merge`): the PR is for a person to approve, and the Factory completes it itself after the build. At run start and on
`--run-id` resume the PR is asked; a registry PR the Factory merged itself (the run's ledger has its `merged` row for that PR, or a
`code_merged` row, so the paired merge owns the PR) is not refused, so resuming or re-running that run works as before. The refusal says
what to do next. The handover and the P/UI files are then read from a detached worktree of the
registry at S under `.factory/runs/<id>/registry-at-commit`, and S and the PR are recorded in `registry.json` there and in the run
ledger (`registry_approved`). `--registry-pr <url> --registry-commit <sha>` give them by hand when the ledger row is not available.
A change sent before registry PRs (a `merge_commit`, no `pr`) and single-item handovers run as before.

### New projects and run results

A brand-new project needs no repository first: when `--repo` is missing or an empty folder, `run`
creates it as a git repository with one empty baseline commit on the base branch (a repository
with no commit gets the same baseline). A folder that holds files but is not a git repository is
refused and left untouched.

Every run leaves `.factory/runs/<id>/result.json` (`run`, `status`, `reason`, `exitCode`, `at`) saying
how the last attempt ended, on every exit path: the workflow's own status (`ready_for_review`, `merged`, `parked`,
`failed`, `integration_failed`, `error`, ...), `refused` (budget, nothing to repair), `no_result`,
or, with `exitCode` null, `rejected` (a deterministic check), `cancelled` (Ctrl+C) and `failed` (a
crash, with the exception type). A resume replaces it.

### Keys and the live check

The key never reaches a sandbox, a ledger row or a printed `GatewayOptions` (its `ToString`
redacts it). Opt-in live check on real Claude models (Sonnet plans, Haiku acts; usage tokens are
ledgered and the key is absent from the ledger and the state dir):
`FACTORY_LIVE_ANTHROPIC=1 ANTHROPIC_API_KEY=<key> dotnet test tests/Factory.Integration.Tests --filter LiveAnthropic`.

### Turn routing

Turn routing: by default `HeuristicConfigurator`. With `FACTORY_ROUTER_URL` set (run
`python3 tools/router-sidecar/server.py`), the router decides when its confidence is at least
`FACTORY_ROUTER_MIN_CONFIDENCE` (default 0.7); if the sidecar is down, unsure or garbled, the
heuristic decides. Each `configurator` ledger row names the decider and why. A routing model is
bound in one function, `tools/router-sidecar/router_adapter.py`; none is bound yet, so the sidecar
answers 503. Sidecar tests: `cd tools/router-sidecar && python3 -m unittest test_server`.

### Traces

Traces: a run is one OTel trace (`run <id>`, then `task <id>` per task, then a gen_ai `chat`
span per model call and an `execute_tool` span per tool call); every ledger row carries its
`trace_id`. Spans are exported only when `OTEL_EXPORTER_OTLP_ENDPOINT` is set, or when `LANGFUSE_HOST`, `LANGFUSE_PUBLIC_KEY` and `LANGFUSE_SECRET_KEY` are all set (the endpoint, protocol and auth header are then derived; an explicit endpoint wins; export them in your shell profile so every run has them) (plus
`OTEL_EXPORTER_OTLP_PROTOCOL` / `OTEL_EXPORTER_OTLP_HEADERS`), to Langfuse or any OTLP collector:

```bash
export OTEL_EXPORTER_OTLP_ENDPOINT=http://localhost:3100/api/public/otel OTEL_EXPORTER_OTLP_PROTOCOL=http/protobuf
export OTEL_EXPORTER_OTLP_HEADERS="Authorization=Basic $(printf %s "$LANGFUSE_PUBLIC_KEY:$LANGFUSE_SECRET_KEY" | base64 -w0)"
```

The attribute contract (`Factory.Harness/Telemetry/FactoryTelemetry.cs`): `factory.system`,
`factory.run_id`, `factory.team`, `factory.task`, `factory.element[]`, `factory.decision[]`,
`factory.attempt`, the score `factory.score.task_passed` (1/0, also a `score` span event), and
Langfuse's `langfuse.trace.tags=[designc]` and `langfuse.session.id=<run id>`. Langfuse does not
take scores over OTel; post `task_passed` to its scores API if you want it there as a score.
Prompts and replies stay off spans unless `FACTORY_OTEL_CAPTURE_CONTENT=1`.
Opt-in check against langfuse-local (v4; read back through `/api/public/v2/observations`):
`. ~/Desktop/Coding/langfuse-local/env.sh; FACTORY_LIVE_LANGFUSE=1 dotnet test tests/Factory.Integration.Tests --filter LiveLangfuse`.

### Contract codegen

**Baseline probe (`FACTORY_PROBE=1`, default off).** Before the planner drafts, each in-scope element's frozen `fail_to_pass` tests (designc `tests.json`) run on a throwaway checkout of the base branch, with the handover's frozen test files copied in where the base lacks them. An element whose every test already passes is *satisfied*: the planner brief gets a "Baseline probe" section, and the plan validator refuses a task whose elements are all satisfied and that covers no decision, unless its instructions start `SATISFIED:` with what still has to change. Some passing is *partly* (only the failing tests are work); no test with a command is *unproven* and planned as usual; failures that are all the sandbox's are *unrunnable*. The result is `probe.json` (`factory.probe/2`, one commit per repo) in the run dir and one `probe` ledger row (run ledger only); a resume reuses it. A split run takes one base-branch checkout per repo and runs each check on its element's repo (the test map's, else the handover's); a check with no known repo is not run, so never satisfied. `FACTORY_PROBE_TIMEOUT_MIN` (default 10) caps each test. Judgement is pure F# (`Core/Probe.fs`).

When the handover (`designc.handover.elements/3`) carries operation interfaces, the Factory generates C# from the pinned OpenAPI text before the planner runs, with NSwag `NSWAG_VERSION` pinned in the runner image (`Codegen.nswagVersion`; rebuild the image with `docker/runner/build.sh` after pulling). Per OpenAPI file and repo: `<Stem>.Dtos.g.cs`, `<Stem>.Server.g.cs` (an interface/partial controller for a `serves` end) and `<Stem>.Client.g.cs` (a `calls` end), in namespace `Contracts.<Stem>`. They are seeded into `generated/contracts/csharp/` on the integration branch, which is a protected path (agents cannot write it), and integration verify fails the run `integration_failed` / `generated_code_modified` if any file there is changed, removed or added. The phase writes one `codegen` ledger row (`generated`, `none`, `off`, `reused`, `failed`, `could_not_run`) with a manifest of file hashes; a generation failure ends the run `codegen_failed`. Two runs on the same handover give byte-identical files. `FACTORY_CODEGEN=off` skips the phase. Which repos get C# is `codegen: { csharp: [Api, Worker] }` in the primary repo's `.factory/policy.yaml` (default: every repo that serves an operation; `.` in a single-repo run). TypeScript (X3): `openapi-typescript` (`OPENAPI_TYPESCRIPT_VERSION`, `Codegen.openapiTypescriptVersion`, pinned in the runner image) writes `<Stem>.schema.ts` under `generated/contracts/ts/<Stem>/`, and the Factory itself renders a thin `<Stem>.client.ts` (`create<Stem>Client(baseUrl).<operationId>(...)`, typed from the schema) deterministically from the calls it knows; it does not use `openapi-fetch`, whose output would depend on a second tool's version and on how the client is configured.
Which repos get TS is `codegen: { typescript: [Ui] }` (default: in a split run, repos that call an operation and have a `package.json` on the base branch; in a single-repo run `.` when it has one). The same folder rules apply to both languages: seeded, protected, drift judged over all of `generated/contracts/`. The `codegen` manifest is v2 (`tools`, `files` with their source, `sources` with their operations and schemas). The planner's and each task's brief name the generated code to implement or call (a "Generated contract code" section), and the planner and implementer prompts forbid hand-writing it. `codegen: { handWritten: off|report|block }` (default `report`) sets the `generated_boundary` verify stage: an added line in a task's writable code that calls a pinned operation's path over HTTP by hand, or declares a DTO named like a schema the repo's generated code already covers (calling side only), is a finding that names the generated symbol to use. Report logs it (`reported`) and lets the task through; block fails verify (`blocked`) with the list; a clean attempt logs `clean`. Not generated yet: event contracts. Docker cases: `FACTORY_TEST_DOCKER=1 FACTORY_CONTAINER_ENGINE=docker dotnet test --filter CodegenDocker` (and `CodegenTsDocker`).

**API behaviour tests.** With `designc.handover.scenarios/2` or `/3` the handover's scenarios carry `api` and `entities`; /3 adds a `request` (`path`, `query`, `body`) to each api example. For each scenario whose examples have a request, the Factory writes `generated/contracts/api-tests/<Stem>/<Id>.ApiScenario.g.cs` plus `ScenarioRuntime.g.cs` (read-only, drift-checked, manifest tool `factory`). The serving repo's agent implements `IScenarioAdapter` once (`StartAsync` returns an HttpClient to the running service, `SeedAsync(entity, rows)`, `QueryAsync(entity)`) in a test project that compiles `generated/contracts/api-tests/**/*.cs` and references `JunitXml.TestLogger`. Integration verify runs `dotnet test --filter FullyQualifiedName~Contracts.ApiScenarios` (stage `api-scenarios`); a failure names the scenario, example and row, and blames the tasks of the serving element. No results is `could_not_run`. The generated test passes `request.path` and `request.query` (JSON scalars, bound by parameter name) and `request.body` to the client method. An example without a request (every /2 example) is not generated and is listed as skipped (`needs designc scenarios/3`). The real-NSwag proof is the opt-in `ApiScenarioDockerTests` (`FACTORY_TEST_DOCKER=1`; the runner image must contain NSwag).

### Target repo setup

The target repo needs `.factory/` in its `.gitignore`, and build/test outputs such as
`artifacts/` ignored as well. Otherwise the scope check will see them as changes outside the
task's writes and revert them. Other settings (`FACTORY_MAX_TURNS`,
`FACTORY_POBSERVE_CMD`, …) are listed in `FactorySettings.FromEnvironment`.

**`FACTORY_COMMANDS`** (default `dotnet build;dotnet test;dotnet format`) is the list of command prefixes an agent may run. A command is allowed when it equals a prefix or starts with the prefix and a space, so `node --test` does not allow `node --experimental-strip-types --test x.ts`: list that prefix itself. A refused command is answered with the allowed list. A Node repo needs its own list, for example `npm test;npx vitest;node --test`. `factory-s2 setup --section commands [--repo <folder>] [--commands "<list>"]` suggests a value from the repo (`package.json` gives the Node list, a `.sln`/`.csproj` the dotnet default, both give both) and you confirm or edit it; `config set FACTORY_COMMANDS "<list>"` sets it directly; `config show` and `doctor` report it, and `doctor` warns when the current folder is a Node-only repo and the list has no Node command. The default is never changed for you.

**Property tests (E2, idempotent).** With designc's `property_tests` line in `handover.yaml` (`[{"element","property":"idempotent","operation","key"?}]`; absent in older handovers), the Factory writes `generated/contracts/properties/<element-slug>/IdempotentTests.cs` plus `PropertyRuntime.g.cs` (read-only, drift-checked, manifest tool `factory`; no LLM, no FsCheck). Each test seeds the first API scenario example that has a request for the operation, sends it twice (the same `key` header, value `factory-idempotent-key-1`, when the design names one), and asserts equal status, equal body and unchanged rows of the example's entities after the second call. A first call that is not 2xx fails, so a 404 cannot pass vacuously. The serving repo's test project compiles `generated/contracts/properties/**/*.cs` next to the api-tests and uses the same `IScenarioAdapter`. Integration verify runs them in the same `dotnet test` call as the API scenarios (filter `Contracts.ApiScenarios|Contracts.Properties`), logs one `property_check` row per test (`passed | failed | could_not_run`; a fail also logs `property_failed`, blames the serving element's tasks and goes back in the repair brief), and the registry projector writes a designc check `{kind:check, element, property:idempotent, proof:code, commit, outcome, source:pipeline, check, by:factory-s2}` for pass and fail (nothing for `could_not_run`, e.g. a test project that does not compile the folder). A property with no scenario example that has a request is listed in the ledger as skipped. Real proof: `PropertyTestsRunTests` runs the generated test under `dotnet test` against `tests/fixtures/Fares.Api`'s `POST /bookings/confirm` (passes) and the same code without key dedupe (fails naming both answers).

**Tests named per task.** When the handover carries designc's `tests.json`, each task's brief gets a "Tests for this task" section: the tests that must pass at integration (fail-to-pass), the ones already passing (pass-to-pass) with their commands, and elements with no test. After a task is green, the factory runs its pass-to-pass commands plus the tests its change affects, as one shell line on the worktree (exit codes only, so it works without a JUnit suite), and logs a `verify` row, stage `p2p` (`passed | failed | baseline_red | timed_out | none`, with `TaskId`). Each command is first run once on the integration branch (`p2p_baseline` row, reused on resume); a command that is red there is `baseline_red` and never blocks. `failed` goes back to the agent like a regression. Affected tests: C# via `dotnet-affected` (`--assume-changes` on the projects that own the changed files; installed in the runner image, so rebuild it once with `docker/runner/build.sh`) and TS via `vitest related --run` from the repo's own Vitest. A missing tool or error logs `affected: null` with a `reason` and the run continues on the named set. `FACTORY_P2P_AFFECTED=on|off` (default `on`) turns the affected part off. On `FACTORY_SANDBOX=local` the baseline checkout has no `node_modules`, so Vitest commands read `baseline_red` there. Docker case: `FACTORY_TEST_DOCKER=1 FACTORY_CONTAINER_ENGINE=docker dotnet test --filter AffectedDocker`.

The `ui:` check runs `FACTORY_UI_CMD` (default `npx vitest run --project ui-page --reporter=default --reporter=json --reporter=html`: failure text and diff pictures reach the repair brief, the HTML report is kept under `evidence/ui/` only when the check fails) in the runner image after seeding the handover's `ui-contract/` on the integration branch; see `docs/ui-contract-verify.md` §2. Docker cases: `FACTORY_TEST_DOCKER=1 FACTORY_CONTAINER_ENGINE=docker dotnet test --filter UiPageCheck`. The page tests also log each request to `.factory/requests/`, and the check fails a page that calls an endpoint the spec does not list (`kind: request`; the app's Vitest config needs `api: { allowWrite: true }`). Docker case: `--filter UiRequestsDocker`.

When the handover lists `ui_unchecked` (designc writes it for in-scope UI elements with no screen in `ui.json`), those elements get no `ui:` check, and the Factory says so instead of skipping silently: `factory-s2 check` warns `UI checks will not run: the handover has no UI contract for <elements>` (code `UI_CONTRACT_MISSING`), `run` prints the same warning to stderr at start, logs one `ui_skipped {elements, reason: "no_contract"}` row per run (not repeated on resume; projected to the registry's `pipeline.jsonl` and shown in the PR body as "UI checks did not run"). With `ui_required: true` (the registry requires UI) both refuse instead: `check` reports an error and `run` stops before any model call, telling you to add the screen spec in designc and freeze again. It is judged per element, so a handover with some screens still warns for the rest; with neither key everything is as before. `check` stays read-only and writes no row.

Scenario tests (F1): when the handover carries designc's `scenarios.json` (`scenario_tests` in `handover.yaml`), each frozen `ui-contract/tests/<screen>.scenarios.page.test.tsx` is hash-checked on read, seeded verbatim beside the page test (so an agent edit is drift, and the path is read-only to agents like the rest of `ui-contract/tests/**`) and run by the same `ui:` vitest command. Each screen with scenario tests gets one `stage_verdict` row, stage `scenario`, whose failures are `{criterion: "<id> example <n>", kind: body | not_sent | other}`; a failure blocks like a ui-code failure and a scenario escape is classified `spec_gap`. Docker case: `FACTORY_TEST_DOCKER=1 FACTORY_CONTAINER_ENGINE=docker dotnet test --filter ScenarioDocker`.

Read-only references and their code maps: a handover may name legacy apps as `references: [{key, kind}]`; the person running the build binds each key with `--reference key=path`, and builders read the legacy files through `read_reference` and `list_reference`. When designc extracted a code map for a reference (designc >= 1cb376c, designc PR #37) the entry also carries `map: references/<key>.map.json`, a frozen file listed and hash-checked like any other (the reader rejects a map that is unlisted, absolute or contains `..`). `run --handover <dir>` keeps the map beside the frozen JSON and each run gets a copy. The planner and task briefs then get a "Reference maps" section (key, kind, element and endpoint counts; "map unreadable" when the file does not parse), and the planner, TestAuthor and Implementer get the read-only tool `get_reference_map` (key), which returns the map JSON (capped like other tool output) and nothing outside the handover. The map is frozen evidence of the legacy structure, not the design. Without a map, briefs and tools are unchanged.

The holdout runs after the `ui:` check, only when everything visible passed, and before QA: `FACTORY_UI_HOLDOUT_CMD` (default `npx vitest run --project ui-holdout --reporter=json`) runs the registry's hidden sample in a scratch copy of the integration branch. Acceptance cases marked `holdout: true` need `FACTORY_DESIGNC_DIR` (designc's app folder; its `holdout-spec` generates them) and are `could_not_run` without it. `FACTORY_HOLDOUT_RETRIES` (default 2) is the number of failing runs of the same holdout (per work item) the build is asked to repair; the next one raises a `needs_decision` instead. Docker case: `FACTORY_TEST_DOCKER=1 FACTORY_CONTAINER_ENGINE=docker dotnet test --filter UiHoldoutDocker`. See `docs/ui-contract-verify.md` §2.

UI mutants run after the holdout passes and before QA, when `quality.mutation` is not `off`: each generated mutant (a token prop turned to another value of its group, or a placement removed) is written into the page in a scratch checkout and judged by the page tests (`FACTORY_UI_CMD`). A `ui_mutants` row per screen lists killed, survived, skipped and could-not-run mutants; it never changes the verdict. `FACTORY_UI_MUTANTS_MAX` (default 40) caps the mutants per screen, cut in generate order. Docker case: `--filter UiMutantCheck`.

### Sandbox

Commands run in a per-team Docker container (`FACTORY_SANDBOX=docker`, the default) built
from `docker/runner` with Podman (default) or Docker (`FACTORY_CONTAINER_ENGINE=docker`): `factory-s2 setup --section sandbox` builds it and tests it (see below), or run `docker/runner/build.sh` (honours `FACTORY_CONTAINER_ENGINE`; image
`factory-s2-runner`, override with `FACTORY_RUNNER_IMAGE`). On Linux the worktree is mounted at its own
path and the container runs as you (on Windows see below) with `--network none`, no capabilities, and memory/CPU/pid
limits, and never gets a network. `dotnet restore` runs at start in a separate short-lived container on the bridge that shares the worktree and NuGet cache (ledgered at stage
`restore`), once per project file on disk, from nuget.org only. Before it opens, every restore input
changed since HEAD is checked against an allow-list (packages, project references, compile items,
plain properties); anything else (targets, imports, custom SDKs, nuget.config, .props/.targets)
refuses the restore, which is ledgered as `refused` and goes back to the agent with the reasons. `FACTORY_SANDBOX=local` runs on the host with a scrubbed environment instead. `FACTORY_SANDBOX` is `docker` (unset means the same) or `local`. There is no automatic fallback to the host: if docker cannot start, the run stops with a message that says how to opt in, and a list such as `docker,local` is refused. `local` runs agent-written code on this machine with no isolation, so you choose it yourself (`factory-s2 config set FACTORY_SANDBOX local`) and `doctor` warns while it is set.

Test discipline on a busy machine: a full check and an isolated re-run take one machine-wide slot (a lock file in the user's local app-data folder, `factory/heavy-slot.lock`; the OS frees it if a process dies), so several Factory runs on one machine take turns for them (ordinary per-unit commands only use this run's `FACTORY_HEAVY_SLOTS`), and a run that has to wait says "waiting for the test slot" on stderr and in its ledger (`slot_wait`). When a suite fails, the failing tests alone are re-run once with the machine to themselves (dotnet, pytest and vitest/jest commands are narrowed to those tests; others re-run whole). Passing then means flaky: ledger row `flaky_test`, a "Flaky tests" section in the PR body, and the check does not fail. Failing again is a real failure. A unit's own check is its gates plus the tests the handover names for it; the whole suite and every unit's gates run in the full check (`IntegrationVerifyExecutor.RunFullCheckAsync`) before the PR opens.

Idle handoff: the prompt cache lives five minutes from its last use. If one tool call takes longer than `FACTORY_IDLE_HANDOFF_SECONDS` (default 200, 0 turns it off; a queue wait for a heavy-command slot counts), the turn ends there without being declared done, its turn row says `handoff: idle`, and the next turn starts a fresh agent from the brief with a note that the edits are on the worktree. That costs one small brief instead of resending the whole conversation cold. Turn rows also say `cold: true` when a turn that should have read the cache did not.
An agent's `run_command` gets at most 3 minutes in total (`ScopedWorkspace.DefaultCommandCap`), waiting for a free heavy-command slot and a flaky re-run included. Anthropic's prompt cache lasts 5 minutes from the last model call, and a longer tool call would make the next call pay for the whole conversation again. Longer checks belong to the verify gate, which runs between agent turns.
Docker contract tests are opt-in: `FACTORY_TEST_DOCKER=1 dotnet test --filter DockerSandbox`.

### Private npm feed

By default npm restores from npmjs.org only. If your packages live on a private feed (Azure Artifacts, Artifactory), point `FACTORY_NPMRC` at your own npmrc file: `factory-s2 config set FACTORY_NPMRC ~/factory.npmrc` (or `factory-s2 setup --section npm`). Only the path is stored; with it unset nothing changes. Use `FACTORY_SANDBOX=docker` only with it: the `local` sandbox has no filesystem isolation, so code the agents write can read that file there (`local` never uses the login itself; `doctor` and `run` warn when both are set).

```
# ~/factory.npmrc   (chmod 600; a read-only token, never your personal full-access one)
@acme:registry=https://pkgs.dev.azure.com/acme-org/_packaging/acme-feed/npm/registry/
//pkgs.dev.azure.com/acme-org/_packaging/acme-feed/npm/registry/:_authToken=<read-only-token>
# Artifactory
@acme:registry=https://acme.jfrog.io/artifactory/api/npm/acme-npm/
//acme.jfrog.io/artifactory/api/npm/acme-npm/:_authToken=<read-only-token>
```

Where the login goes: mounted read-only (`/run/factory/npmrc`) into a separate short-lived container that runs only `npm i --ignore-scripts`, for at most the 10-minute restore limit. Not the dotnet restore container, not the team container, not the offline rebuild. With the setting on, dotnet and npm restore in two containers. It is never an argument, environment variable, ledger row, brief, log or error: the file's token, password and auth values and their base64 forms are removed from restore output before anything stores or prints it, and the ledger row says only `npm_login: true`.

It is refused, before any container starts, when the file is missing; is inside the repo, the worktree or the registry (symlinks are resolved); contains `${VAR}` (the variable is named); or names a registry that is not https. npm reads the project's `.npmrc` over yours, so a task cannot add or change a `.npmrc` at any level, or delete HEAD's, and the restore uses HEAD's. In the npm container only, each `.npmrc` HEAD has is replaced by a read-only copy without its login lines (`_authToken`, `_auth`, `_password`, `username`, `email`, `always-auth`, `certfile`, `keyfile`, host-keyed or not), so a committed `_authToken=${NPM_TOKEN}` cannot hide your login; its registry lines stay, and one with a `${VAR}` or without https is refused, naming the file. The copies live outside the worktree and are deleted afterwards; the worktree's file is never written. A repo `.npmrc` with `FACTORY_NPMRC` unset is refused (the restore never uses it); `factory-s2 check --repo` warns about it before a run. A new or changed lockfile entry may resolve from npmjs.org or from an https registry named in HEAD's `.npmrc` or your file (scheme, host and path prefix on a segment boundary); a `@scope` whose registry is set may resolve only from that one. A restore that fails with 401, 403 or E404 on a scoped package says so in one line and points here. Docker case: `FACTORY_TEST_DOCKER=1 FACTORY_CONTAINER_ENGINE=docker dotnet test --filter PrivateNpmFeedDocker`.

**Native Windows (podman, no WSL distro needed).** Not tested on Windows yet: it was written and unit-tested on Linux, and the first real run on Windows is the first test. Podman on Windows runs containers in a small Linux VM (a "podman machine"), so a path like `C:\work\x` does not exist inside the container. The Factory mounts the worktree at `/work` there and translates paths in both directions (`PathMap`); on Linux nothing changes. Steps from PowerShell:

```
git pull
factory-s2 setup --section sandbox     # finds podman, offers to create/start the machine, builds the 5 GB image, tests the sandbox
factory-s2 doctor
```

`setup --section sandbox` is safe to run again and prints one line per step with its time. It asks before `podman machine init` or `podman machine start` (under `--yes` it takes the default, start yes and init no, and says so), never installs anything, and announces the image build (about 5 GB, several minutes) before it starts. It needs designc's app folder for the image (`FACTORY_DESIGNC_DIR`, or `--designc-dir`). It then runs a real sandbox on a scratch folder (write, chmod, read back on the host, symlink, an offline run, delete from the host), trying the container users `0:0`, `1000:1000` and `keep-id` in turn and saving the first that works as `FACTORY_CONTAINER_USER`. npm is checked once afterwards with that user (the bridge network reaches the public registry, a restore runs, what it wrote can be deleted from the host); if your company blocks the public registry that check only prints a WARN and setup still succeeds, because a repo with a private feed uses its own `.npmrc` and login, which this check does not test (`uid:gid` or `keep-id`; on Linux the default is your own `id`).
A failure prints a cause and a fix and no paths, names or tokens, so it can be pasted; a certificate error is named as the likely company proxy re-signing TLS. `preview`, `replay`, `check` and `run` ask the engine first and say if the machine is stopped, the image is missing or the VM has less than the 4 GB the sandbox asks for. A WSL-based machine takes its memory from WSL, not from podman: the fix printed is `memory=6GB` under `[wsl2]` in `%UserProfile%\.wslconfig`, then `wsl --shutdown` (this stops every running WSL distro), then `podman machine start`; `podman machine set --memory` is for a Hyper-V machine only. Setup creates the machine with plain `podman machine init`. Python for designc is found as `python3`, then `python`, then `py -3` (the Microsoft Store stub is skipped); `doctor` says which and whether PyYAML loads. Factory worktrees are checked out with `core.autocrlf=false` and `core.longpaths=true`; your own checkout keeps its settings. `.gitattributes` keeps LF in the files that go into the image. `FACTORY_SANDBOX=local` still works everywhere. Not built: `node_modules` in a named volume (a very large `npm install` over the VM's file share may be slow).

### PObserve

PObserve runs as an integration verify step: the runner image carries the PObserve CLI (built
from P at a pinned commit; it is not published) and `pobserve-check <specs-dir> <Spec> <logs>`,
which compiles the `.p` files in pobserve mode with the factory's generic parser
(`tools/pobserve-parser`). The logging contract, stated in every brief that has an event
vocabulary, is one line per event containing `pobserve <event> <payload> key=<id>` (scalar payload or
none; other text on the line is ignored; each key is checked as its own history), e.g.
`INFO pobserve eCommitted 3 key=Q-42`.

The design decides which specs run: designc lists them in the handover's `pobserve` line (`handover.yaml`, `[{spec, events, elements}]`).
Integration verify (and `close`, on the merged commit) runs one `pobserve-check` per listed spec over the logs in
`FACTORY_POBSERVE_LOGS` (default `artifacts/test-logs`, relative to the worktree). The handover's frozen `behaviour/` is copied under
the worktree for the run and removed after; each spec runs in the folder of the P project that declares it (a `.pproj` folder, as P
checks do). Every spec is its own `Verify` row and projects to designc's `checks.jsonl` as `check` with `criterion: "pobserve/<Spec>"`,
`exit_code`, and `payload {run_id, spec, handover, verdict}` (`verdict`: pass, violation, malformed or error). A handover with no
`pobserve` line runs nothing, as before. `FACTORY_POBSERVE_CMD` still wins when set: it runs as one command with no per-spec result, e.g.
`FACTORY_POBSERVE_CMD="pobserve-check /path/to/handover/behaviour NoLostUpdate artifacts/test-logs"`
(the path must be inside the sandbox's worktree mount when `FACTORY_SANDBOX=docker`). Exit 2 is
a spec violation, 4 a malformed event line. Tests: `FACTORY_TEST_DOCKER=1 dotnet test --filter PObserve`.

### Reruns

How reliably do the agents get a task to Passed? `rerun` makes k fresh attempts at one task,
each its own run (`rerun-<task>-<time>-k<n>`: an integration branch from `--base` and a fresh
worktree), through the same task loop as `run`. Nothing is merged and no PR is opened:

```bash
dotnet run --project src/Factory.S2 -- rerun --handover <handover> --plan plan.json --task T-001 --k 3 --repo <target repo>
#   rerun-T-001-…-k1: passed, 3 turns, tokens 600/120
#   …
# T-001 k=3: passed 2/3 (67%), turns mean 3.0, tokens in/out mean 500/100
```

Outcomes are `passed`, `failed` or `blocked` (a needs-decision; reruns never answer one).
The tasks it depends on are not replayed, so point `--base` at a branch that has their work.

### Regeneration

Regeneration drill: change a decision in Designc, re-freeze the handover, and run again
`--since` the run that built the previous freeze, from a base that has its merged work:

```bash
dotnet run --project src/Factory.S2 -- run --handover <re-frozen handover> --repo <target repo> --since <previous run id>
```

The run reuses the previous plan (re-stamped with the new freeze and re-validated; if it no
longer fits, the planner redrafts). `Regeneration.between` diffs the bound decisions: a task
re-runs if it covers a changed, added or removed decision, or touches an element one binds
(before or after). Every other task is ledgered `carried` and not run. The `regenerate` plan row
and `.factory/runs/<id>/regeneration.json` record the diff. Integration verify still runs the
whole suite. Element-only changes (code areas, risk) and the dependents of a re-run task do not
trigger a re-run.

### Merge policy

The merge policy comes from the target repo's `.factory/policy.yaml` (read from the base
checkout, never a task worktree):

```yaml
merge:
  enforcement: review          # default; review = never merge, the run ends at the PR;
                               # auto = merge on green; tiered = the tier decides approvals
  approvers: [alice, bob]
  autoMergeMaxRisk: low
  autoMergeMaxChangedLines: 400
```

`FACTORY_MERGE_ENFORCEMENT` and `FACTORY_MERGE_APPROVERS` (comma-separated) override the file.

The same file can name the repo's one verify script:

```yaml
verify:
  command: npm run verify      # runs in every task's verify, beside the plan's own checks; a failure fails the task
  parity: npm run parity       # for the UI parity gate (phase 7c)
```

One source of truth: the editor hook, the git hooks, CI and the factory all run these same scripts, so what
passes here passes there. Agents can't skip hooks: `--no-verify` is refused in `run_command`, in the tool
policies (`policies/s2/*.yaml`) and in this repo's `.claude/settings.json`.

### Review, close and merge

In review mode a green run ends `ready_for_review` (exit 0) with the PR url, or without a
PR host with the integration branch to merge yourself; the factory never merges. The handover
stays open until you record the merge:

```bash
dotnet run --project src/Factory.S2 -- close --repo <target repo> --run-id <id> [--registry <registry repo>] [--github | --azdo] [--by <you>]
```

`close` confirms the merge (with a PR host the PR is merged or completed; without, the integration branch is in
the base branch, or after a squash merge `--by` says you merged it). The base may have moved since
integration verify, so it runs the integration suite, PObserve, the frozen acceptance specs and the
token lint again (as configured) on the merged commit
(`origin/<base>` after a fetch with a PR host). Green: it logs the merge and closes the handover
in the registry. Red: it logs the failures and refuses; the handover stays open until the base is
fixed and `close` passes. The decision checks are not re-run: they check the registry's models,
not the code. Once the merge is recorded the run is complete and `close` removes its worktrees and local
`factory/<id>/*` branches (again on any later `close`, if that was interrupted); the ledger and
`.factory/runs/<id>/` stay as its record, and remote branches are left alone. Blocks (a scope leak, a protected path changed, a pending manual
check) stop the run in every mode; it ends `merge_blocked` with the blocks in the PR body.

In tiered mode with `--github`, approvals are PR comments from the allow-listed `approvers`:
`/approve <sha> <reason>` (one per approver; a lone approver meets two approvals with two distinct
reasons, recorded `single_operator: true` on the Merge ledger row). The sha is the PR head the person
looked at (7 or more hex characters); the parked message prints the exact line to paste. An `/approve`
that names another commit, or none, does not count: after a push the run asks again and says how many
earlier approvals went stale. The Factory also reads the PR head from GitHub: if it is not the commit the Factory pushed (someone pushed to the PR branch), the run parks naming both shas and no approval counts until a person looks. The merge itself is pinned with `--match-head-commit <approved sha>`, so a push after approval makes GitHub refuse and the run parks (`merge_refused`) instead of merging unseen code. Auto-merge (non-approval tiers) is not pinned. `/verified T-001: <check>`
to record a manual check as done. Too few approvals parks the run (`parked: awaiting_approval
<url>`, exit 3); re-run with `--run-id` after commenting. Without `--github` the console asks.

`--azdo` uses Azure DevOps Repos through the az CLI: install `az` with the `azure-devops`
extension and log in (`az login`, or `AZURE_DEVOPS_EXT_PAT`). The organisation, project and repo
come from the repo's `origin` remote, so nothing about them is configured here. Runs push the
integration branch and open (or reuse) a PR; auto mode sets auto-complete with squash; `close`
finds the completed PR. Tiered approval on Azure DevOps is the branch policy, not `/approve`
comments and not the approver list: the run merges only when the PR head is the commit the Factory
pushed, a blocking required-reviewer policy exists and every blocking policy is `approved`. It then
completes the PR (squash) pinned to that commit, so ADO refuses if the source moved. Park reasons:
`pr_head_moved`, `policy_missing`, `awaiting_approval`, `merge_refused`. `doctor` warns when the
target branch has no blocking reviewer policy that resets votes on push. PR descriptions over Azure DevOps' 4000-character limit are cut with a note.

Opt-in live test (opens and closes a real PR):
`FACTORY_LIVE_GITHUB=xMikeTR/fares-sample FACTORY_LIVE_APPROVER=<login> dotnet test tests/Factory.Integration.Tests --filter LiveGitHub`

## Selfcheck (local CI)

Checks what is **committed**, in a clean worktree and a container with no network, and records the result on the commit as a git note. It calls no model.

```mermaid
flowchart LR
  C[commit] --> W[clean git worktree]
  W -->|dotnet restore, nuget.org only| R[restore]
  R -->|--network none| B[build]
  B --> T1[tests-core] --> T2[tests-integration] --> S[sabotage] --> K[contracts] --> D[docs]
  D --> N[git note refs/notes/selfcheck + JSON on stdout]
  N --> H[pre-push hook gates main and release/*]
```

### Use it

1. Build the runner image once: `FACTORY_CONTAINER_ENGINE=docker docker/runner/build.sh` (Podman is the default engine).
2. Check HEAD: `FACTORY_CONTAINER_ENGINE=docker scripts/selfcheck.sh`. Progress goes to stderr, one JSON record to stdout. Commit first; uncommitted changes are not checked.
3. The `contracts` stage compares the fixtures under `tests/Factory.Integration.Tests/Fixtures/designc` with designc. Point it at a checkout with `--designc <dir>` (else `FACTORY_DESIGNC_DIR`, else `../designc`). A fixture behind designc HEAD is a warning; `--strict-contracts` makes it a failure.
4. Other forms: `--commit <sha>`, `--stage build|tests-core|tests-integration|sabotage|contracts|docs` for one stage, `--local` to run on the host. A `--stage` or `--local` pass is printed but exits 1, because it never counts as a pass.
5. See the last result: `scripts/selfcheck.sh --status [sha]`. It exits 0 only for a full, container, passing record.
6. Gate pushes: `scripts/selfcheck.sh --install-hook`. A push to `main` or `release/*` is refused unless the tip commit has a current container pass (tip only; `--no-verify` skips it). An existing hook that is not ours is never overwritten.

Exit codes: 0 pass, 1 a check failed, 2 could not run, 3 no record (`--status` only). A failed stage does not stop the later ones. A record is current only while `checks_hash` matches (`scripts/selfcheck.sh` and `scripts/selfcheck/**`; `--checks-hash [sha]` prints it).

The `docs` stage fails when a doc line is over its length limit, when the README test counts differ from the run, or when an old system name is still used. It is the reason a test-count change belongs in the same commit as the tests.

## Commands

Per-command flags are the header comment of `src/Factory.S2/Program.cs`.

| Command | What it does |
|---|---|
| `setup`, `setup profile <name>`, `config show [--profile n]\|set\|unset`, `doctor` | The wizard, the config file and the check; see [Set up](#set-up) |
| `check` `<handover dir \| h.json> [--registry r] [--repo .] [--reference key=path]... [--json]` | Everything `run` would refuse the handover for, before any run, with no model call; see [Check a handover](#check-a-handover) |
| `validate`, `dispatch` `--handover h.json --plan plan.json` | Deterministic checks and the wave layout. No agents |
| `run` `--handover <h\|dir> --repo . [--registry r] [--base main] [--run-id id] [--github \| --azdo] [--since <run>] [--repair <integration_failed run> [--diagnose]]` | A real run; `--since` regenerates, `--repair` fixes a failed integration |
| `rerun` `--handover h --plan p.json --task T-001 [--k 3] --repo .` | k fresh attempts at one task, nothing merged |
| `close` `--repo . --run-id id [--registry r] [--by you]` | Record the merge and close the handover |
| `qa` `--repo . --run-id id` | Follow-up QA, no author |
| `mutation-full` `--repo . --run-id id` | Stryker over every file at the merged commit (refused before `close`); report only, a `verify`/`close` row `mutation_full`. `FACTORY_MUTATION_FULL_TIMEOUT_MIN` (default 120) |
| `ci-report` `--repo . --run-id id --check ...` | Record a CI failure against the run |
| `digest` `--registry r [--last-look ms] [--wip 3] [--notify-state f]` | What needs you, what failed, what is done |
| `pull-plan`, `metrics` `--registry r` | Read-only reports |
| `budget` `--repo . [--registry r] [--no-report]` | Item budget; exit 2 when exceeded, then `run` exits 4 |
| `budget-import`, `router-stats` | Prices and spend in; what the router learned out |
| `parity` `--registry r --item W-1 [--repo .] [--base-url u]` | Designc recorder at HEAD (work VM); see `docs/parity-runbook.md` |
| `features` `[--profile name]` `--registry r [--handover h] --repo . --designc d --start "cmd" --base-url u [--api-base-url a] [--feature id] [--journey id] [--item W-1] [--param n=v]` | Starts the app itself in dev (refuses a URL already served), runs each feature journey through designc with `--allow-writes` (safe because the Factory started the app), reads back its effect, records one `feature_result` per feature at HEAD via `designc record`; exit 0 / 1 / 3 / 2 as parity; see `docs/parity-runbook.md`. Signed-in apps: `--profile` with an auth file and scope fetches the token itself; by hand, `export FACTORY_FEATURES_TOKEN=$(node <designc>/scripts/auth-save.js token --base-url u --file f --api-scope s)` just before the run (tokens last ~1 h; sent only to the origin the effect is read from, `--api-base-url` when set else `--base-url`; never logged) and `--param auth=<absolute path> --param apiScope=<scope>` (absolute: the Factory launches designc node from its own cwd); two-port app (UI :5174, API :5000): `--start "<api cmd>" --start "<ui cmd>" --base-url http://localhost:5174 --api-base-url http://localhost:5000 --param auth=<abs path> --param apiScope=<scope>` (the effect is read from the API and `--param apiBaseUrl=<a>` is forwarded to designc unless you pass one); an unexpected 401/403 on the effect is `could_not_run` |
| `preview` `--registry r --screen s --repo app [--designc d]` | Renders a screen's spec with the app's library in the runner image (scratch worktree at HEAD; `FACTORY_UI_PREVIEW_CMD`) into `ui/previews/<screen>/` and appends `ui_preview_rendered`; exit 0 / 3 could not run / 2; see `docs/ui-contract-verify.md` §1 |
| `replay` `--registry r --scenario id [--repo app]` | Renders the scenario's screen in the runner image against `parity/har/<id>-legacy.har` served as MSW handlers (scratch worktree at HEAD, `FACTORY_UI_CMD`, no ledger row); exit 0 served from the HAR / 1 the page asked for a request the HAR lacks / 3 could not run / 2 error; see `docs/ui-contract-verify.md` §7 |
| `parity-decisions` `--registry r` | A needs_decision per failed parity scenario; exit 2 when raised |
| `intake` `--registry r --id BUG-1 --spec ... --origin ... --ref ...` | Bug intake |
| `jira-mirror` `--registry r [--snapshot jira.json] [--apply [--comment]]` | One-way mirror of ledger state to Jira; see below |
| `ux-review` `--repo . --handover h [--judge [--item W-1 --registry r --threshold 3.5]]` | Freeze-time UX review; `--judge` is paid, opt-in |
| `repro` `--repo . --summary "..."` | Paid, opt-in |
| `compare-browser` `--repo . --runs a,b` | CLI vs MCP browser tool |

### Check a handover

`factory-s2 check <handover dir>` lists, in one pass, what `run` would refuse a handover for, so a design can be fixed before a run starts. It calls the functions `run` calls (the reader, `--reference` / `designc.json` binding, the stale check, `PlanPreflight`, `FACTORY_CONTRACTS`, the approved previews, the contract codegen targets); there is no second copy of a rule. No model is called.

```
factory-s2 check handovers/20261211-ab12cd34 --registry ../registry [--repo ../app] [--reference key=path]... [--json]
factory-s2 check --elements elements.json --handover-yaml handover.yaml [--registry ../registry]   # a draft: staged in a temp dir, then read like a frozen one
```

`--registry` supplies `designc.json` references and the stale check, so a draft in a temp dir outside the registry is checked against it. `--repo` adds the inside-the-repo rule for references and the repo's codegen policy. A handover JSON file is accepted too (no stale check, no previews). Exit 0 when there are no errors, 1 on errors, 2 on a usage error.

Plain output is one line per issue (`error CODE [element]: message`, then `fix: ...`). With `--json` it prints `{"ok":bool,"errors":[{"code","element"?,"decision"?,"message","fix"}],"warnings":[...]}`. Codes:

| Code | Kind | Meaning |
|---|---|---|
| `READER_ERROR` | error | The frozen handover cannot be read (missing or edited file, bad manifest); nothing further is checked |
| `REFERENCE_UNBOUND`, `REFERENCE_PATH_MISSING`, `REFERENCE_INSIDE_REPO`, `REFERENCE_UNKNOWN_KEY`, `REFERENCE_FLAG_INVALID` | error | A read-only reference has no usable folder (after the `designc.json` fallback); `element` is the reference key |
| `NO_ELEMENTS_IN_SCOPE` | error | Nothing to build |
| `NO_CODE_AREA` | error | An in-scope container or component has no code area, own or inherited; `element` is its id |
| `DECISION_NOT_PLANNABLE` | error | A bound decision binds no in-scope element with a code area, so `UncoveredDecision` is certain; `decision` is its id |
| `NO_AGENT_CONTRACT` | warning, error under `FACTORY_CONTRACTS=require` | A design agent has no compiled contract |
| `UI_PREVIEW_UNTRUSTED` | error | An approved preview is missing, extra or changed after the approval |
| `CODEGEN_CONTRACT_CLASH` | error | Two OpenAPI contracts would generate the same file stem (skipped when `FACTORY_CODEGEN=off`) |
| `STALE_HANDOVER` | warning | The registry holds a newer frozen handover of the same item (`run` refuses it unless `--allow-stale-handover`) |

### Split repos

An app in two repositories: freeze a handover whose elements carry `repo` (`Api` / `Ui`, set in designc with `d.repo`), then give the run both: `run --repo Api=../api --repo Ui=../ui`. The first is primary. A task works in one repo (its repo is derived from its elements, never planned). Plan validation rejects a task whose elements span repos (`MixedRepoTask`), an element repo the run was not given (`UnknownRepo`), and a dependency cycle through the other repo among tasks whose writes overlap (`CrossRepoCycle`), because the dispatcher would have to merge them into one team and a team never spans repos. With OpenAPI files pinned in the handover (`contracts_api`) Api and Ui tasks run in parallel; with none, every Ui task waits for every Api task.

### Jira mirror

Ledger to Jira, never the other way. Each work item's state is compared with its Jira issue (found by the item's requirement key): a move is planned, an issue already in sync is left alone, and **drift (a human changed the issue) is flagged as `item_awaiting_human`, never overwritten**.

- **Dry-run by default.** Nothing is written without `--apply`.
- **Source:** `--snapshot jira.json` (offline) or `JIRA_URL` plus `JIRA_TOKEN` (and `JIRA_USER` for Basic auth; without it the token is sent as a Bearer PAT). Jira Cloud REST v3 only; there is no Data Center variant.
- **`--apply --comment`** also posts the evidence after each move: the work item and run, the commit, and the latest result per gate. A pass with uncommitted changes is marked "not evidence". A failed comment is reported and does not undo the move. `--comment` without `--apply` prints the comment it would post.

## Status

Tests: Core 600/0 (`dotnet run --project tests/Factory.Core.Tests`), Integration 1898/0 (`dotnet test tests/Factory.Integration.Tests`). Opt-in suites (live model, Langfuse, GitHub, Docker, PObserve) are off unless their `FACTORY_LIVE_*` / `FACTORY_TEST_DOCKER` variable is set. Nothing paid runs without you asking; no live Jira, UX-judge, diagnosis, repro or Playwright-CLI-with-a-model run has been made yet.

| Area | Where | State |
|---|---|---|
| Rules: paths, plan validation, dispatch, task state, merge tiers, regeneration | `Factory.Core` (F#) | Built, tested |
| MAF workflow, teams, sandbox, verify, quality gates (mutation, coverage, fitness, UI guard) | `Factory.S2`, `Factory.Harness`, `Factory.Quality.*` | Built, tested; run live on real models |
| Work intake: work items, WIP/dependency/conflict/budget scheduler, digest, S3 metrics | `Core/Work.fs`, `Scheduler.fs`, `Board.fs`, `Digest.fs`, `Metrics.fs` | Built; a person still pulls (`item_pulled` is human-only). The digest lists `item_budget` rows under Waiting, as designc does |
| Per-run registry streams and single-writer fold | `Harness/Registry/RunLedgerStream`, `LedgerFold` | Built |
| UI acceptance: frozen spec hash check, Playwright run, `ui_acceptance_failed`, repair runs, bug intake, token lint | `Core/UiAcceptance.fs`, `VerifyRunner`, `S2/Repair.cs`, `BugIntake` | Built |
| Item budget: measure, report, and refuse a new run when exceeded | `Core/ItemBudget.fs`, `ItemBudgetReport` | Built |
| Freeze-time UX review and `item_judge` (gradient, never decides Done) | `Core/UxReview.fs`, `UxReviewRunner`, `ItemJudgeReport` | Built; paid, opt-in |
| Jira mirror (one-way, drift flagged not overwritten; REST and snapshot) | `Core/JiraMirror.fs`, `JiraMirrorReport`, `JiraRestClient` | Built; stub-tested only. `--comment` (with `--apply`) posts gate evidence as a Cloud v3 comment; Jira Cloud only, no Data Center variant |
| Router task spec: risk and data class from the handover requirement (`requirement_risk`, `requirement_data_class`), else element max and config | `Core/Router.fs`, `Json.parseHandover`, `DesigncHandoverReader` | Built; designc writes the keys, and a handover without them falls back to the old behaviour |
| C# contract codegen (R5a): NSwag DTOs, server interface and client from the pinned OpenAPI, before the planner | `Core/Codegen.fs`, `S2/Codegen/`, `CodegenPolicyFile` | Built, tested with a fake generator; the real NSwag runs in the opt-in `CodegenDocker` case (needs the runner image rebuilt) |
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
prompts/                 planner, task-planner and executor system prompts (reviewed like code)
schemas/                 plan and handover JSON Schemas
sql/ledger.sql           Postgres ledger + System 3 starter views
examples/fares-v3/     Booking lost-update handover and a valid plan
```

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
  pipeline stalled, the design does not need to change, and to start again with a new run id.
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

## CI for heavy suites, then a bug-fix run

Keep the pre-commit checks under 3 s (`check_quality`) and run long suites in CI, so the run ends instead of waiting on them. When CI fails, record it against the run:

```
# Change runs: a unit whose gates fail ends the run as a checkpoint. Fix the design on change/<id>, re-send, approve the new
# head on the registry PR, then resume the same run (factory-s2 run --handover <handover> --run-id <id>).
factory-s2 ci-report --repo . --run-id <id> --check "<CI check>" --log ci.log [--file a.cs,b.cs | --task T-001] [--commit <sha>]
factory-s2 run --handover <handover> --repo . --repair <id>
```

`ci-report` blames the tasks whose `writes` or `testWrites` match the failing files (or the task you name) and writes one `ci_failed` ledger row each, carrying only the log tail. Nothing is guessed: if no task owns the files it says so. `--repair` then re-runs only the blamed tasks from the run's integration branch, with the CI failure as their brief. A chain of repairs stops after `FACTORY_MAX_FIX_ROUNDS` rounds (default 2) and asks for a person.

To measure it: compare tokens per passing task from `by_role` for a run that ran the suite itself against one that offloaded it to CI plus its repair round.
