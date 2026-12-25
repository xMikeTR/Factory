# factory-s2: the coding pipeline

`factory-s2` builds code from a design. It takes a **frozen handover** from designc (the design tool) and turns it into reviewed, merged code. Every step is written to a ledger, so you can see what happened and why.

The rule behind every feature: **agents propose, deterministic code and humans decide.** Only two places call a model: the planner, and the turn loop inside each team. Plan validation, dispatch, task state, merge rules and gates are plain code. The parts that must be correct are written in F#.

New here? Read this page top to bottom, then open [docs/guide.html](docs/guide.html) for a walkthrough. Every command is in [docs/cli.md](docs/cli.md), or run `factory-s2 help`.

## What it does

```
 designc                         factory-s2 run
 -------                         --------------------------------------------------------
 design, decisions   freeze      plan      dispatch     team loop            verify    PR
 requirements   ---------------> (model) -> (code) --> (agents write  ---> (whole  -> (a person
                    handover                  waves     code in a            suite)    reviews)
                                                        sandbox)                          |
                                                                                          v
                                 ledger + .factory/runs/<id>/  <---------------------  close
```

| Step | What happens | Who decides |
|---|---|---|
| **Plan** | The planner drafts tasks from the handover: which elements, which files each may write, what to verify | A model proposes; the plan validator accepts it or sends the errors back |
| **Dispatch** | Tasks whose writes overlap share a team; teams run in waves, in parallel | Plain code |
| **Team loop** | Each team plans, acts, checks scope, then runs verify | A model acts; the scope check and verify decide. A question it cannot answer becomes a *needs-decision* for designc |
| **Integration verify** | The whole suite and the frozen acceptance specs run on the integrated branch | Plain code |
| **Merge** | A PR is opened. By policy it stops at review, merges on green, or asks for approvals | The merge policy and a person; the Factory never merges in review mode |
| **Close** | You record the merge; the Factory re-checks the merged commit and closes the handover | Plain code |

Details of each step: [docs/running.md](docs/running.md).

## What you need

| Need | Why |
|---|---|
| .NET 9 SDK | the Factory is a .NET program |
| git | each run works in its own worktree and branch |
| podman, or docker | agent commands run in a container, never on your machine. Linux: install either. Windows: podman (it runs a small Linux VM) |
| A model | one of: an OpenAI-compatible gateway, Anthropic, Vertex AI, or your Claude subscription through the local `claude` CLI |
| A designc registry folder with a frozen handover | what gets built |

## Install

```bash
git clone <this repo> && cd factory-s2
bash scripts/install.sh        # puts a `factory-s2` wrapper in ~/.local/bin; safe to re-run
factory-s2 help                # check it works
```

On Windows (PowerShell):

```powershell
powershell -ExecutionPolicy Bypass -File scripts\install.ps1   # then open a new terminal
```

The wrapper runs this clone from source, so `git pull` updates it. Without installing, run `dotnet run --project src/Factory.S2 -- <command>` from the repo root. More: [docs/setup.md](docs/setup.md).

## Set up

```bash
factory-s2 setup     # one question at a time; Enter accepts the [default]
factory-s2 doctor    # checks it; one line per problem, with the exact fix
```

`setup` writes `~/.config/factory/factory.json` (move it with `FACTORY_CONFIG`). It never stores a secret: API keys stay in environment variables, and the wizard prints the `export` line for you. It makes no model call unless you say yes to the connection test.

Pick a provider:

| Provider | You need |
|---|---|
| OpenAI-compatible gateway (default) | `FACTORY_GATEWAY_URL` and `FACTORY_GATEWAY_KEY` |
| Anthropic | `ANTHROPIC_API_KEY` |
| Vertex AI | `gcloud auth application-default login` and a project |
| Claude subscription | `claude login` once. No key |

`doctor` ends with `all fine` or `N problem(s)`. Fix those before a run. All settings: [docs/configuration.md](docs/configuration.md).

**Windows with podman.** Run `factory-s2 setup --section sandbox`: it finds podman, offers to start the podman machine, builds the runner image (about 5 GB) and tests it. This is supported in code, but it has not been tried on a real work machine yet. If it fails, the message names the cause and the fix. Details: [docs/sandbox.md](docs/sandbox.md#windows-with-podman).

**Tracing (optional).** Langfuse or other OpenTelemetry tracing is off unless you configure it, and `doctor` says how to turn it on, or, once configured, tests the connection. See [docs/configuration.md](docs/configuration.md#traces).

## First run

Check the handover first. It costs nothing and makes no model call:

```bash
factory-s2 check ../registry/handovers/fares-v3 --registry ../registry --repo .
```

Then run it:

```bash
factory-s2 run --handover ../registry/handovers/fares-v3 --repo . --registry ../registry --run-id first
```

Use a run id you can remember. It names the run folder and is how you resume. A real run calls a model and costs money.

**From designc.** If the registry's `designc.json` has a `dispatch` command, the Design sidebar shows **Build it <id>** for the newest handover. It opens a confirm card with the exact command; Confirm types it into designc's Terminal panel and runs it. Resume asks the same way. See the designc README, "Dispatching a handover to a coding agent".

While it runs you see one line per step. It ends with a status, and the exit code tells you how:

| Exit | Status | Meaning |
|---|---|---|
| 0 | `ready_for_review`, `merged`, `auto_merge_enabled` | Done. Without `--github` or `--azdo`, the PR is written to `.factory/runs/<id>/`. Review it, merge it, then `factory-s2 close` |
| 3 | `parked`, `checkpoint`, `checkpoint_drift` | Stopped on purpose. It waits for a decision or a design fix |
| 1 | anything else | Failed. See below |
| 4 | `refused` | Refused before starting, for example an item over budget |
| 2 | | A usage error or a setup problem, reported before anything started |

## When a run fails

Ask the Factory why. It reads the run's files only: no model, no network, no container.

```bash
factory-s2 explain first --repo .      # no run id means the latest run
```

It prints the outcome, where it stopped, the cause, what to do next, a short timeline and the raw files. `--save` writes `explain.md` into the run folder. A failed run also prints `To see why: factory-s2 explain <id>`.

| What `explain` says | What to do |
|---|---|
| `setup` | The sandbox or a stage could not run. Fix what the evidence names (`factory-s2 doctor` helps), then re-run with the same `--run-id` |
| `plan_preflight` | The design cannot be planned as it stands. Fix it in designc, send it, approve it, then start a run on the new handover |
| `checks_unrunnable` | The frozen acceptance checks cannot start in the target repo (a file, config or package is missing; the message names it and the install command). Nothing was installed. Fix it on the base branch, then start a **new** run |
| `usage_limit` | The model account's usage limit was reached (the run is parked, exit 3). Nothing failed and nothing is lost. After the limit resets (`explain` says when, if the CLI did), run the command `explain` prints, which resumes the same `--run-id` |
| `merge_conflict` | Two branches of the run changed the same lines and git could not combine them (the run is parked, exit 3). Nothing failed and nothing is lost; no merge is left half done. `explain` names the two branches, the files and the folder: in that folder run the `git merge` it prints, fix the files, `git add` only those, `git commit --no-edit`, then resume the same `--run-id`. Without that merge the resume parks again with the same reason. Nothing is resolved for you and no model is asked |
| `worktree_race` | Git failed while two worktrees were created at once (an older Factory build). Nothing was built wrong. Update Factory, then re-run with the same `--run-id` |
| `needs_decision` | The run is parked on a question. Answer it in designc, then re-run with the same `--run-id` |
| `tests_failed`, `review_open`, `codegen_failed`, `cancelled` | Fix the failing check or the open review finding, then re-run with the same `--run-id` |
| `scope_reverted`, `tool_format`, `reply_cut_off`, `no_progress` | A task stalled and was abandoned. The design does not need to change. Start again with a **new** `--run-id` |
| `turn_budget`, `verify_budget` | A task used all its turns (`FACTORY_MAX_TURNS`, default 8) or verify attempts (`FACTORY_MAX_VERIFY_ATTEMPTS`, default 3) before it passed. Re-run with the same `--run-id` and a higher limit: it carries on and keeps its uncommitted changes |
| `drift` | Registry main moved after approval. In designc bring main into the change branch and send it again, approve the new commit on the registry PR, then re-run with the same `--run-id` |
| `none` | The run ended well. Nothing to fix |
| `in_progress` | The run has no recorded end. It is still running, **or the process was crashed or killed**. See below |
| `unknown` | Read the evidence and the raw files `explain` lists, in `.factory/runs/<id>/` |

`explain` also says where the fix belongs: the design, the setup, the code or the Factory itself.

A **change run** (a handover that changes an existing design) can end as a `checkpoint`: one unit's gates failed, and no PR was opened. Fix the design on the change branch, send it again, approve the new head on the registry PR, then resume the same run: `factory-s2 run --handover <handover> --repo . --run-id <id>`.

Three things to know:

1. **A crash or a kill may leave no end row.** If the process died before the run ended, the ledger has no `run_ended` row, so `explain` has little to say. `result.json` is written on every ordinary exit, including a crash with an exception, but not when the process is killed.
2. **The same run id does not retry an abandoned task.** Where `explain` says to start again, use a new `--run-id`. Where it says to resume, use the same one.
3. **Resume is `run ... --run-id <id>`** with the same handover. `run` prints `re-run with --run-id <id> to resume` when it starts.

More on checkpoints, merging and CI failures: [docs/running.md](docs/running.md).

## Commands

All of them, grouped by goal, with flags and one example each: [docs/cli.md](docs/cli.md). In the terminal:

```bash
factory-s2 help               # the list, in groups
factory-s2 help run           # flags, an example and exit codes for one command
```

| Group | Commands |
|---|---|
| Set up | `setup`, `config`, `doctor`, `check`, `validate`, `features` |
| Run | `run`, `rerun`, `close`, `verify`, `preview`, `replay` |
| Debug | `explain`, `qa`, `repro`, `ci-report`, `mutation-full`, `ux-review`, `compare-browser` |
| Track work | `digest`, `pull-plan`, `metrics`, `budget`, `budget-import`, `router-stats`, `jira-mirror`, `intake` |
| Rarely used | `dispatch`, `parity`, `parity-decisions`, `gate-shadow` |

## Try it without a model

No agents or network needed:

```bash
dotnet run --project tests/Factory.Core.Tests            # the rules, tested; all passed
dotnet run --project src/Factory.S2 -- validate --handover examples/fares-v3/handover.json --plan examples/fares-v3/plan.json
dotnet run --project src/Factory.S2 -- dispatch --handover examples/fares-v3/handover.json --plan examples/fares-v3/plan.json
```

## The docs

| Page | What is in it |
|---|---|
| [docs/guide.html](docs/guide.html) | A walkthrough, with pictures |
| [docs/cli.md](docs/cli.md) | Every command |
| [docs/setup.md](docs/setup.md) | Install, the setup wizard, run profiles |
| [docs/configuration.md](docs/configuration.md) | Providers, routing, prices and budget, keys, traces |
| [docs/running.md](docs/running.md) | How a run works, merge policy, review and close, reruns, handover checks, Jira mirror |
| [docs/target-repo.md](docs/target-repo.md) | Contract codegen, the target repo's policy files, PObserve |
| [docs/sandbox.md](docs/sandbox.md) | The container sandbox, the private npm feed, Windows with podman |
| [docs/selfcheck.md](docs/selfcheck.md) | The checks CI would run, locally |
| [docs/reference.md](docs/reference.md) | Status, code layout, interfaces with designc, design decisions |
| [ARCHITECTURE.md](ARCHITECTURE.md) | The living map: diagrams, modules, dated change log |
| [docs/evals/](docs/evals/) | Eval method and contract |

## Where the old README went

This page used to hold everything. Nothing was dropped; each section moved.

| Old section | Now |
|---|---|
| How a run works | [docs/running.md](docs/running.md#how-a-run-works), and the picture above |
| Quick start | [Try it without a model](#try-it-without-a-model), and [docs/setup.md](docs/setup.md#quick-start-no-model-needed) |
| Install the command | [Install](#install), and [docs/setup.md](docs/setup.md#install-the-command) |
| Set up, Run profiles for `features` | [Set up](#set-up), and [docs/setup.md](docs/setup.md#set-up) |
| Configure a real run, Per-task model routing, Prices spend and budget, Agent contracts | [docs/configuration.md](docs/configuration.md) |
| Keys and the live check, Turn routing, Traces | [docs/configuration.md](docs/configuration.md#keys-and-the-live-check) |
| Run it, New projects and run results | [docs/running.md](docs/running.md#run-it) |
| Contract codegen, Target repo setup, PObserve | [docs/target-repo.md](docs/target-repo.md) |
| Sandbox, Private npm feed, Native Windows (podman) | [docs/sandbox.md](docs/sandbox.md) |
| Reruns, Regeneration, Merge policy, Review close and merge | [docs/running.md](docs/running.md#reruns) |
| Selfcheck | [docs/selfcheck.md](docs/selfcheck.md) |
| Commands | [docs/cli.md](docs/cli.md) |
| Check a handover, Split repos, Jira mirror, CI for heavy suites | [docs/running.md](docs/running.md#check-a-handover) |
| Status, Layout, Interfaces with designc, Design decisions | [docs/reference.md](docs/reference.md) |
