# AGENTS.md

Guide for coding agents working in this repo. Humans: start at [README.md](README.md).

## What Factory is

`factory-s2` builds code from a design. It takes a frozen handover from designc (the design tool), plans tasks, runs agent teams in sandboxed git worktrees, verifies on the integrated branch and opens a PR for a person to review. Every step goes to a ledger. Rule: agents propose, deterministic code (mostly F#) and humans decide. Only the planner and the per-team turn loop call a model. Design detail: [ARCHITECTURE.md](ARCHITECTURE.md).

## Folder map

| Folder | What is in it |
|---|---|
| `src/Factory.Core` | Pure F# rules: plan validation, dispatch, task state, gates, merge policy |
| `src/Factory.Harness` | C# adapters: sandbox, git, gateway/model clients, registry and ledger readers, telemetry |
| `src/Factory.S2` | The `factory-s2` CLI, run workflow, team loop, verify and quality gates |
| `src/Factory.Quality.FSharp` | F# quality adapter (coverage and mutation checks for F# repos) |
| `tests/Factory.Core.Tests` | Core tests: a plain F# runner executable (`dotnet run`), not xUnit |
| `tests/Factory.Integration.Tests` | xUnit tests for Harness and S2, including fixtures copied from designc |
| `tests/fixtures`, `tests/selfcheck` | Sample target repos and acceptance check scripts used by tests |
| `kit` | The UI contract kit shipped to target repos (`VERSION`, `MANIFEST.sha256`) |
| `catalog` | Model catalog (`models.yaml`) |
| `policies` | Tool and role policy YAML (`policies/s2/*`) |
| `prompts` | Agent role prompts (planner, implementer, reviewer, qa-author, ...) |
| `schemas` | JSON schemas: handover, plan, budget import |
| `sql` | Ledger schema (`ledger.sql`) |
| `templates` | Files installed into target repos (`husky` hooks) |
| `tools` | Side programs: `router-sidecar`, `pobserve-parser` |
| `examples` | Sample budgets, a fares-v3 target, Jira mirror sample |
| `docker` | The runner image (`docker/runner`) |
| `scripts` | Install, selfcheck, warnings ratchet, self-ratchet (size and CRAP on `src/`), handover freeze helper |
| `docs` | Guides: cli, configuration, running, setup, sandbox, selfcheck, ...; `docs/changes/` is change history |

## Before a PR

Run `scripts/selfcheck.sh` (it checks the committed HEAD, so commit first). It builds and tests in a container with no network and calls no model. It needs a container engine and the runner image: `FACTORY_CONTAINER_ENGINE=docker docker/runner/build.sh` once, then `FACTORY_CONTAINER_ENGINE=docker scripts/selfcheck.sh` (Podman is the default engine). Exit 0 is a pass. If you change test counts, update the README counts in the same commit. Details: [docs/selfcheck.md](docs/selfcheck.md).

## Fast loop

`scripts/fast-check.sh [path ...]` builds and tests the working tree with no commit, container or model call (Windows: `scripts/fast-check.ps1`). With no argument it takes the files changed against `origin/main` (committed, staged, unstaged, untracked); otherwise pass a `.csproj`/`.fsproj`, a directory or a source/test file. It maps each changed file to the affected project: Core changes build Core and its dependents and run the whole Core runner; Harness/S2/Quality.FSharp changes run the Integration tests whose file name matches the changed file; Integration test changes run that file's tests; docs and scripts need nothing. Tests with `Docker` in the name are skipped. Warm runs take under 60 s. It stops at the first failure (exit 1; 2 if it cannot run) and is not a selfcheck pass. (The script arrives with PR #133; until that is merged, use the commands below.)

Run tests by hand:

- Core (no filter, the runner executes every test): `dotnet run --project tests/Factory.Core.Tests`
- One Integration project: `dotnet test tests/Factory.Integration.Tests`
- One Integration test or class: `dotnet test tests/Factory.Integration.Tests --filter "FullyQualifiedName~ClassOrTestName"`
- Skip container tests: add `--filter "FullyQualifiedName!~Docker"`. Docker tests are opt-in with `FACTORY_TEST_DOCKER=1`.

## Glossary

Shared terms (handover, registry, work item, gate, decision, ...) are defined in designc's [UBIQUITOUS_LANGUAGE.md](https://github.com/xMikeTR/designc/blob/main/UBIQUITOUS_LANGUAGE.md). designc's glossary wins on shared terms. Factory-only terms:

- **Run**: one `factory-s2 run`, with its own id, worktree and `.factory/runs/<id>/` folder.
- **Ledger**: the append-only record of every step of a run (`sql/ledger.sql`, JSONL rows).
- **Task**: a unit of the plan: the elements it covers, the files it may write, what to verify.
- **Team**: tasks whose writes overlap, run together in one worktree.
- **Wave**: a set of teams with no dependency between them, run in parallel.
- **Scope check**: after an agent acts, confirms it wrote only inside its task's allowed paths.
- **Verify**: the deterministic pass/fail for a task (red evidence, green, stashed-implementation run, pass-to-pass).
- **Integration verify**: the whole suite and frozen acceptance specs on the integrated branch.
- **Needs-decision**: a question an agent cannot answer, sent back to designc.
- **Ratchet**: a count that may not get worse than a committed baseline (warnings, file size, CRAP per function). `scripts/self-ratchet.sh` runs the file-size and CRAP ratchet on Factory's own `src/` (about 3 minutes: it collects coverage); a file over 1000 lines may not grow and a function over CRAP 30 may not get worse, so split a big file or add tests rather than raising `quality/self-ratchet-baseline.json`. After a refactor that lowers a number: `scripts/self-ratchet.sh --update`.
- **Selfcheck**: the local CI, run on a commit in a container; records a git note.
- **Checkpoint**: how a change run ends when a unit's gates fail; no PR is opened.
