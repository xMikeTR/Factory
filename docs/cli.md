# Command guide

Every `factory-s2` command, grouped by what you want to do. Each has its purpose, flags, one example and its exit codes. The same text is in the terminal: `factory-s2 help` lists the commands and `factory-s2 help <command>` (or `factory-s2 <command> --help`) shows one.

Back to the [README](../README.md).

| I want to... | Group |
|---|---|
| get configured and check a handover before spending anything | [Set up](#set-up) |
| build a handover and finish what a run leaves open | [Run](#run) |
| find out why a run ended the way it did, or re-measure it | [Debug](#debug) |
| see what needs a person, what failed, what it cost | [Track work](#track-work) |
| special cases: plans, legacy parity, gate shadowing | [Rarely used](#rarely-used) |

Exit codes: `0` success, `1` the command found a problem, `2` usage error (a missing or unknown flag), `3` could not run or stopped part-way (parked, checkpoint), `4` refused (over budget, or a criterion in scope has a case with no check of its own). Each command lists its own.

Add `--repo <dir>` to point at the code repo; it defaults to the current folder for most commands.

## Set up

### `setup`

Ask a few questions and write the config file (no secrets, no model call).

```
factory-s2 setup [--section models|sandbox|contracts|pobserve|langfuse|npm|code-prs|commands|file-size] [flags] [--yes]
factory-s2 setup profile <name>
```

- `--section <name>`: ask only one section
- `--yes`: accept every default without asking
- `--provider p, --project x, --region r, --gateway-url u, --gateway-timeout s`: answer the provider questions
- `--model-frontier m, --model-standard m, --model-small m`: answer the model questions
- `--reviewer-model m | --reviewer-same-family`: answer the reviewer question
- `--code-prs host|local, --commands "<prefixes;...>", --repo <folder>`: code PRs and the commands an agent may run
- `--file-size-mode off|report|block, --max-file-lines <n>`: file-size section (default block, 1000)
- `--sandbox s, --designc-dir <designc app folder>`: sandbox section
- `setup profile <name>`: save a run profile for `features`

Example:

```bash
factory-s2 setup --section models
```

Exit codes: 0 written or nothing to write, 2 usage error or input ended.

The config file is `$FACTORY_CONFIG`, else `$XDG_CONFIG_HOME/factory/factory.json`, else `~/.config/factory/factory.json`. It shows the change as a diff and asks before writing. More: [setup.md](setup.md).

### `config`

Show, set or remove one FACTORY_* setting in the config file.

```
factory-s2 config show [--profile <name>] | config set <NAME> <value> | config unset <NAME>
```

- `show`: every setting with where it came from (env, file or default); secrets only as set or unset
- `set <NAME> <value>`: write one setting; a secret is refused
- `unset <NAME>`: remove one setting from the file
- `--profile <name>`: show a saved run profile

Example:

```bash
factory-s2 config set FACTORY_SANDBOX docker
```

Exit codes: 0 ok, 2 usage error.

Names the Factory does not know are refused with the closest match. More: [setup.md](setup.md).

### `doctor`

Check the settings and the tools a run needs. One line per problem, with the fix.

```
factory-s2 doctor
```

Example:

```bash
factory-s2 doctor
```

Exit codes: 0 all fine, 1 problems found.

Never makes a model call. When the newest frozen handover lists acceptance specs, it also checks that they can start in the repo (the spec files are beside the handover, and the runner, its config and the packages the specs import are declared on the base branch) and names each thing missing with its install command; it installs nothing. With tracing off it prints one note on how to turn it on. With Langfuse or another OTLP endpoint configured it tests the connection (a short, read-only request; no trace is sent) and reports ok or wrong keys with the fix; an endpoint that is not answering is a note (exit code unchanged), since runs never wait on tracing. Tracing is off unless configured, see [configuration.md](configuration.md#traces).

### `kit`

Add or update the UI preview kit in an app (ui-contract/preview/), or say whether it is current. Writes nothing else.

```
factory-s2 kit add --app <dir> [--update] [--json]
factory-s2 kit status --app <dir> --json
```

- `--app <dir>`: the app folder
- `--update`: overwrite files that differ from the kit (add refuses without it)
- `--json`: machine-readable output (state: missing | current | behind | edited)

Example:

```bash
factory-s2 kit status --app . --json
```

Exit codes: 0 ok, 1 add refused (a file differs and no --update, or a link under the preview folder), 2 usage error (or status found a link).

The kit ships with Factory (`kit/`, `kit/VERSION`). See [ui-contract-verify.md](ui-contract-verify.md#preview-kit).

### `check`

Everything `run` would refuse a handover for, before any run. No model call.

```
factory-s2 check <handover dir | handover.json> [--registry <dir>] [--repo <dir>] [--reference key=path]... [--json]
factory-s2 check --elements e.json --handover-yaml h.yaml
```

- `--registry <dir>`: the registry checkout
- `--repo <dir>`: the code repo (default .)
- `--reference key=path`: bind a read-only reference (repeatable)
- `--json`: print {ok, errors:[{code, element, ...}]}
- `--elements, --handover-yaml`: check a draft staged in a temp folder

Example:

```bash
factory-s2 check ../registry/handovers/fares-v3 --registry ../registry --repo .
```

Exit codes: 0 ok, 1 errors, 2 usage error.

Same functions `run` uses, so a handover that passes `check` will not be refused for those reasons. That includes `ACCEPTANCE_WITHOUT_CHECKS` (error): an in-scope criterion with a case that has no assertion of its own. `ACCEPTANCE_CHECKS_UNKNOWN` (warning) says an older handover does not record which cases have checks. More: [running.md](running.md#check-a-handover).

### `validate`

Check a plan file against a handover. No agents, no git.

```
factory-s2 validate --handover <h.json> --plan <plan.json>
```

- `--handover <file>`: the handover
- `--plan <file>`: the plan

Example:

```bash
factory-s2 validate --handover h.json --plan plan.json
```

Exit codes: 0 valid, 1 invalid.

Deterministic. Use it on the example in `examples/fares-v3/`.

### `features`

Run each feature journey against a running app and record the result.

```
factory-s2 features [--profile <name>] --registry <dir> --repo <dir> --designc <dir> --start "<cmd>" --base-url <url> [flags]
```

- `--profile <name>`: a saved run profile (flags given here win)
- `--registry, --repo, --designc`: folders (designc: or FACTORY_DESIGNC_DIR)
- `--start "<cmd>"`: command that starts the app (repeatable)
- --base-url <url>, --api-base-url <url>, --start-timeout <s>
- --feature <id>|all, --journey <id>, --item W-1, --adapter web|fixture:<file>, --param name=value, --out <dir>
- `--handover <dir>`: read the journeys from a frozen handover

Example:

```bash
factory-s2 features --profile myapp --feature all
```

Exit codes: 0 pass, 1 fail, 3 could not run, 2 error.

Starts the app itself (refuses a URL that is already served), runs each feature journey through designc with `--allow-writes` (safe because the Factory started the app), reads back its effect and records one `feature_result` per feature at HEAD. Signed-in apps: a profile with an auth file and scope fetches the token itself; by hand, set `FACTORY_FEATURES_TOKEN` just before the run. An unexpected 401 or 403 on the effect is `could_not_run`. See [setup.md](setup.md#run-profiles-for-features) and [parity-runbook.md](parity-runbook.md).

## Run

### `run`

Build a frozen handover: plan, teams, verify, merge.

```
factory-s2 run --handover <h.json | handover dir> --repo <dir> [--registry <dir>] [--base main] [--run-id <id>] [--github | --azdo] [flags]
```

- `--handover <path>`: the frozen handover (a designc handover folder or its json)
- `--repo <dir>`: the code repo (a worktree is made per run)
- `--registry <dir>`: the registry checkout (approvals and status)
- `--base <branch>`: branch to merge into (default main)
- `--run-id <id>`: name the run; the same id resumes a run that stopped at a checkpoint or was parked
- `--github | --azdo`: open and merge PRs on that host (with FACTORY_CODE_PRS=host)
- `--registry-pr <url> --registry-commit <sha>`: give a change handover's approved registry PR by hand, when the ledger row is not available
- `--since <run id>`: the previous run this one follows
- `--repair <run id> [--diagnose]`: fix an integration_failed run (at most FACTORY_MAX_FIX_ROUNDS rounds)
- `--reference key=path`: bind a read-only reference (repeatable)
- `--allow-stale-handover`: run a handover although the registry holds a newer one for the same item (warns)

Example:

```bash
factory-s2 run --handover ../registry/handovers/fares-v3 --repo . --registry ../registry --run-id first
```

Exit codes: 0 merged / auto_merge_enabled / ready_for_review, 3 parked or checkpoint (including `awaiting_merge`: the build passed and only a person's merge answer is missing, with no terminal to ask on), 1 anything else, 4 refused (budget), 2 usage error.

A new run opens a worktree and branch, plans, builds, verifies and ends with a PR or a stop. Every exit path writes `.factory/runs/<id>/result.json`. When a run ends parked, at a checkpoint or failed, it prints `To see why: factory-s2 explain <id>`. To resume a parked or checkpointed run, give the same `--run-id`. To build again instead, give a new `--run-id`: it continues `change/<name>` from where the older run stopped, and the older run can then no longer be resumed (its folder is kept, nothing is deleted). A run that is still running is never taken over. A run that crashed or was killed before it ended may have no `run_ended` row, so `explain` can say little (see [Debug](#debug)). More: [running.md](running.md).

### `rerun`

Run one task k times, fresh each time. No merge.

```
factory-s2 rerun --handover <h.json | dir> --plan <plan.json> --task T-001 [--k 3] --repo <dir> [--registry <dir>] [--base main]
```

- `--task <id>`: the task
- `--k <n>`: attempts (default 3)
- `--plan <file>`: the plan

Example:

```bash
factory-s2 rerun --handover h.json --plan plan.json --task T-001 --k 3 --repo .
```

Exit codes: 0.

Does not merge and does not touch the registry. See [running.md](running.md#reruns).

### `close`

Record that a person merged a review-mode run's PR, so the registry closes the handover.

```
factory-s2 close --repo <dir> --run-id <id> [--registry <dir>] [--by <you>] [--base main] [--github | --azdo]
```

- `--run-id <id>`: the run whose PR was merged
- `--by <you>`: who merged
- `--github | --azdo`: confirm the merge on that host

Example:

```bash
factory-s2 close --repo . --run-id first --registry ../registry --github
```

Exit codes: 0 merge recorded, 1 otherwise.

For review-mode runs: you merge the PR yourself, then run `close`. The Factory re-checks the merged commit and closes the handover in the registry. See [running.md](running.md#review-close-and-merge).

### `verify`

Record a manual check for a task, so the run can reach the merge.

```
factory-s2 verify --repo <dir> --run-id <id> --check "T-001: <check name>" --by <you> [--outcome done|deferred] [--note "why"]
```

- `--check "<task>: <name>"`: the check
- `--by <you>`: who did it (Tiered: an approver)
- `--outcome done|deferred`: (deferred needs --note)
- --note "why"

Example:

```bash
factory-s2 verify --repo . --run-id first --check "T-001: login" --by me
```

Exit codes: 0 recorded, 1 refused.

For a task whose check needs a person. Then run `factory-s2 run ... --run-id <id>` again to reach the merge.

### `dev-session`

Run one development app in a dedicated Factory worktree at the committed `--base` revision (default `HEAD`). Edit the reported `worktree` to see updates when the app supports hot reload. The original checkout stays separate. The detached development checkout stays available after the app stops. To preserve commits beyond the life of that checkout, create a branch using `git -C <worktree> switch -c <branch>`.

```bash
factory-s2 dev-session --repo . --command 'npm run dev -- --host 127.0.0.1 --port 5173 --strictPort' --port 5173
```

Use a foreground command and bind the app to `127.0.0.1` on the selected port. Factory supplies `HOST` and `PORT` to the command. The `--ready-path` defaults to `/` and must return an HTTP 2xx directly. The `--ready-timeout` defaults to 60 seconds (range 1–600) and starts when Factory launches the command. Standard output contains JSON state transitions. Application output goes to standard error. Keep this Factory process alive while working.

The default container uses the existing sandbox limits, guarded dependency restore and an offline app process. Factory checks readiness inside the container. A container session has no browser URL. Set `FACTORY_SANDBOX=local` explicitly to work with a trusted app in your local browser. Local mode runs on your host without filesystem or network isolation and expects the app command to bind only to loopback. Use the command to install dependencies in the fresh local checkout. That install counts toward the readiness timeout.

```bash
FACTORY_SANDBOX=local factory-s2 dev-session --repo . --command 'npm ci && exec npm run dev -- --host 127.0.0.1 --port 5173 --strictPort' --port 5173 --ready-timeout 180
```

Development sessions operate on code. They do not consume a frozen handover, render baseline evidence, or grant production approval.

In local mode on Linux and other systems with `setsid`, the command runs in its own process group and Factory kills the whole group when the session ends, so a server it backgrounded does not keep the port. On Windows (no Job Object yet) and where `setsid` is missing, only the direct process tree is killed; a daemonised background server can outlive the session.

#### Live checks in trusted local sessions

Pass `--check-profile ./check.json` with `FACTORY_SANDBOX=local` to run a check as you edit the session worktree. Relative profile paths resolve from your current directory. Factory freezes the profile at startup. Docker sessions reject this option.

```json
{
  "name": "Server syntax",
  "command": "node --check server.cjs",
  "inputs": ["server.cjs"],
  "timeoutSeconds": 10
}
```

List every file the check needs. Factory polls about every 300 ms and waits for a stable sample before starting a check. It copies the declared bytes into a fresh temporary directory and runs the command there, with at most one check running at a time. If a newer input revision is observed, Factory cancels the superseded run and discards its result. Missing, unreadable, non-regular or oversized inputs mark the revision `could_not_run`. Restoring a valid input allows the check to run again. Check failures leave the app running. Factory discards check output.

A profile may be up to 64 KiB, with 1–64 unique files at up to 4 MiB each and 16 MiB total. Input paths are relative to the development worktree and use forward slashes. Traversal, `.git`, symlinks, reparse points, directories and wildcard paths are rejected. The timeout defaults to 30 seconds and accepts 1–600 seconds. An optional `modelRevision` is a caller-supplied 64-hex digest recorded as a fixed label for this session.

To identify the model used by each check, set `modelInput` to an exact path from `inputs` and omit `modelRevision` from the profile. The path can be up to 512 characters with no leading or trailing whitespace. Factory reports the SHA-256 of that file's sampled bytes as the check's `modelRevision`.

An optional `exitMessages` object maps exit codes to profile text, for example `{"0":"Model check passed","7":"Model differs"}`. Use decimal keys from `0` to `255` without leading zeroes, and nonblank messages of up to 240 characters without control characters. Factory uses the configured text for matching exit codes on completion. Unmapped codes retain the default messages.

Use a self-contained trusted command that reads the staged files, writes only inside its working directory and stops its child processes. Local execution uses host tools and allows filesystem and network access. The temporary directory and input path checks provide no security isolation from hostile code or concurrent filesystem changes. The input hash covers the declared file paths and their copied bytes. The harness hash covers the exact profile bytes. Toolchain, environment, dependencies outside the declared files and the running app are outside that evidence. Factory does not write these results to the delivery ledger.

### `dev-session-status`

```bash
factory-s2 dev-session-status --repo . --session <id> --json
```

Use the original repo and the 32-character ID printed by `dev-session`. When overriding `FACTORY_STATE_DIR`, use the same absolute directory for start, status and stop. The JSON contains `schemaVersion` (1), `sessionId`, `status`, `sandbox`, `repo`, `worktree`, `commit`, `url`, `message`, and `updatedAt`. The worktree and commit become available after checkout. The URL is set for a ready local session. Readiness is checked at startup. The status reader checks whether the Factory owner still exists and reports `interrupted` when it cannot confirm the owner of an active session.

The optional `validation` object is null when no profile is configured. It contains `name`, `status`, `revision`, `inputHash`, `harnessHash`, `modelRevision`, `durationMs`, `exitCode` and `message`. Check status is `pending`, `running`, `passed`, `failed`, `could_not_run` or `stale`. The revision increases as Factory observes changed inputs, independently of the session's Git commit. Hashes are lowercase SHA-256 digests. `inputHash` is null until a complete input revision is available. Stopping, stopped, failed or interrupted sessions report validation as `stale`.

When the profile names a `modelInput`, validation includes that path. The sampled `modelRevision` is null until the check has a complete input revision and whenever a declared input is missing or invalid.

### `dev-session-stop`

```bash
factory-s2 dev-session-stop --repo . --session <id>
```

The Factory owner stops the foreground app and removes its dedicated container, if any. Ctrl+C also stops the session. A forced kill can leave the app process or container running. The status command reads the owner record and leaves cleanup to you. Look for an orphaned container with `podman ps --filter name=s2-dev-` (or the configured engine) and match its worktree mount before removing it. The checkout and session record remain on disk. After saving your changes, you can remove the dedicated checkout with `git worktree remove <worktree>` from the original repo.

### `preview`

Render a screen's spec with the app's library in the runner image.

```
factory-s2 preview --registry <dir> --screen <screen> --repo <app> [--designc <dir>]
```

- --screen <name>
- `--repo <app>`: the app
- `--designc <dir>`: or FACTORY_DESIGNC_DIR

Example:

```bash
factory-s2 preview --registry ../registry --screen login --repo .
```

Exit codes: 0 rendered, 3 could not run, 2 error.

Renders in the runner image from a scratch worktree at HEAD (`FACTORY_UI_PREVIEW_CMD`) into `<registry>/ui/previews/<screen>/` and appends `ui_preview_rendered`. Needs the sandbox. See [ui-contract-verify.md](ui-contract-verify.md).

### `replay`

Replay a recorded legacy scenario against the page in a scratch copy of the repo.

```
factory-s2 replay --registry <dir> --scenario <id> [--repo <dir>]
```

- --scenario <id>
- --registry <dir>
- `--repo <dir>`: (default .)

Example:

```bash
factory-s2 replay --registry ../registry --scenario S-1
```

Exit codes: 0 served from the HAR, 1 the page asked for a request the HAR lacks, 3 could not run, 2 error.

Renders the scenario's screen in the runner image against `parity/har/<id>-legacy.har` served as MSW handlers (scratch worktree at HEAD, `FACTORY_UI_CMD`, no ledger row). Needs the sandbox. See [ui-contract-verify.md](ui-contract-verify.md).

## Debug

### `arch`

Judge the working tree against the design's allowed edges (project references, TS imports) with the run's own rules. No run, no model, no container.

```
factory-s2 arch check [--handover <dir | handover.json>] [--repo [<alias>=]<dir>] [--baseline <file>] [--base <branch>] [--since <ref>] [--json]
```

- `--handover <path>`: the frozen handover (default: the newest in `<registry>/handovers`)
- `--repo <dir>`: the code repo (default .); `--repo Ui=<dir>` judges only the elements of repo Ui; with several named repos each is judged with its own elements
- `--baseline <file>`: element pairs to treat as debt (a saved `--json` output, or `[{"from","to"}]`) instead of the base branch
- `--base <branch>`: the branch whose crossed pairs are debt (default main)
- `--since <ref>`: also fail on existing debt in any file changed in the working tree since `<ref>` (committed, staged, unstaged or untracked). Touched files leave clean; use it before committing. Existing findings of hard invariants in touched files block too (soft never do)
- `--json`: print `{ok, new, touchedDebt, debt, invariants:{new, debt, touchedDebt}, handover:{path, hash}, notes}`

Example:

```bash
factory-s2 arch check --handover ../registry/handovers/fares-v3
```

Exit codes: 0 clean or debt only, 1 a new violation (a new edge, or a new finding of a hard invariant; with `--since`, also existing debt in a touched file), 2 usage error, no handover, an unreadable handover or baseline, or a failure to read the code (never 1, so a CI gate cannot mistake it for a violation).

It is read-only: the handover directory is read in memory (not frozen into `.factory/handovers/` as `run` does), and the base-branch checkout is made in a scratch folder and removed afterwards.

It is the same judge and ratchet a run uses (`AllowedEdges`): a pair of elements the base branch already crossed is debt (printed, never failing); a new pair is a violation, printed as `[EDGE from->to]` with Why, Fix and Model lines. TS imports are read with `depcruise` when it is on the PATH (otherwise a note says they were skipped). Type use across assemblies needs a build, so only a run judges it. With `--since <ref>` the debt rule changes for files you changed: a pair the base already crossed is still excused in files you left alone, but not in a file changed since `<ref>` (the same rule a run applies to the files a task touches; hard rules only, and every allowed-edge violation is hard). A project reference counts as touched only when its own `.csproj` changed; type use across assemblies counts when any file in the project's folder changed. Those print as `Existing debt in a touched file` followed by the usual Why, Fix and Model lines, and exit 1. For a Claude Code or other builder: `factory-s2 arch check --handover <dir> --since main` before committing. In CI or a pre-commit hook, one line:

```bash
factory-s2 arch check --handover ../registry/handovers/fares-v3 || exit 1
```

Model-owned taste rules (`invariants.json` in the handover, from designc) are judged by the same command. The only rule on the menu is `structured-logging`: a log call whose message is built from a string (an interpolated string with a value, a `+` concatenation, `string.Format`, F# `sprintf`, a JS template literal with `${}`) is a finding; a constant message with the values as arguments is not. Each finding prints as `[INV <id>] file:line (hard|soft)` with Why, Fix and Model lines. Hard findings that are new fail the check; soft ones are advisory (`N advisory` in the summary); findings already on the base branch are debt (`debt: INV <id> file:line`). `--baseline` may also carry `invariants.debt` (`[{invariant, file, text}]`), so a saved `--json` output round-trips. In a run, the same judge runs at the verify gate (stage `invariants`, same off/report/block mode as `quality.allowList`) and in `check_quality`.

### `self-ratchet`

Factory's own size and CRAP ratchet on its own `src/`: a file over 1000 lines may not grow, a function over CRAP 30 may not get worse, a new one may not start over. No model, no container. `scripts/self-ratchet.sh` collects coverage and calls it (`--update` there lowers the baseline).

```
factory-s2 self-ratchet [--repo <dir>] [--baseline <file>] [--coverage <dir>] [--update [--allow-raise]]
```

- `--baseline <file>`: the committed baseline (default `quality/self-ratchet-baseline.json`)
- `--coverage <dir>`: Cobertura reports to join (without them every function is uncovered: existing ones are skipped, new ones judged at 0%)
- `--update`: lower the baseline to the current numbers; refuses when one is higher
- `--allow-raise`: with `--update`, write the baseline as it is now (first run, or an agreed raise)

Example:

```bash
factory-s2 self-ratchet --coverage .factory/self-ratchet/coverage
```

Known limit: functions are keyed by file, qualified name and, for overloads, their source order (`Name#1`, `Name#2`). Adding or removing an overload shifts the keys of the ones after it, so they are judged against a neighbour's baseline or as new. Without coverage data, an existing function is judged at its complexity as a lower bound (CRAP is never below it).

Exit codes: 0 pass, 1 a file or function grew, 2 cannot run.

### `explain`

Why a run ended the way it did, and what to do next. Read-only.

```
factory-s2 explain [run-id] [--repo <dir>] [--json] [--save]
```

- `run-id`: the run (default: the latest run in the repo)
- `--repo <dir>`: (default .)
- `--json`: machine-readable output
- `--save`: write explain.md into the run folder

Example:

```bash
factory-s2 explain first --repo .
```

Exit codes: 0 explained, 1 no runs or no ledger rows.

Reads the ledger and the run folder; no model, no network, no container. The cause is one of: `in_progress`, `none`, `drift`, `setup`, `plan_preflight`, `checks_unrunnable`, `codegen_failed`, `scope_reverted`, `tool_format`, `reply_cut_off`, `no_progress`, `turn_budget`, `verify_budget`, `usage_limit`, `merge_conflict`, `worktree_race`, `tests_failed`, `needs_decision`, `review_open`, `cancelled`, `paused`, `unknown`, and it says where to fix it (design, setup, code, factory). If the run has no `run_ended` row (a crash or a kill), it says the run "has not ended" and has little else to report. Some causes say to start again with a new run id, because the same id does not retry an abandoned task; others say to re-run with `--run-id <id>` to resume.

### `stop`

Stop a run: cancel it now, or pause it after the tasks running now. Never kills a process.

```
factory-s2 stop <run-id> [--pause] [--repo <dir>]
```

- `run-id`: the run to stop
- `--pause`: start no new task, let the running ones finish, then park the run ("paused by you")
- `--repo <dir>`: the code repo the run used (default .)

Example:

```bash
factory-s2 stop first --pause --repo .
```

Exit codes: 0 asked, recorded, or already ended, 1 no such run or cannot tell, 2 usage error.

`stop` writes a request file (`stop-request.json`) in the run folder; the running run reads it within a second, so it works from another terminal and on every OS. Without `--pause` the run is cancelled and ends as `cancelled` (resume with the same `--run-id`). A merge in progress is finished first, so nothing is left half-merged; if the run then ends with its real result (for example `ready_for_review`), that result stands, the stop is dropped, and the run says it had already finished. With `--pause` the run starts no new task, the running ones finish, and it ends as `parked`; `explain` then says "paused by you, resume with ...". If the run's process is gone, `stop` records the run as cancelled instead. If it cannot tell, it says so and changes nothing. See `docs/reference.md`, "Stopping a run".

### `qa`

Follow-up QA: measure the run's protected tests again, with no author.

```
factory-s2 qa --repo <dir> --run-id <id> [--registry <dir>] [--base main]
```

- --run-id <id>

Example:

```bash
factory-s2 qa --repo . --run-id first
```

Exit codes: 0 clean, 1 findings or no tests, 3 timed out.

No author is involved: the run's protected tests are measured again.

### `repro`

Turn a bug report into reproduction steps. Makes a model call (paid).

```
factory-s2 repro --repo <dir> --summary "..." [--run-id <id>] [--branch <b>] [--registry <dir>] [--base main]
```

- `--summary "..."`: the bug
- `--run-id <id>`: a run to learn from
- --branch <b>

Example:

```bash
factory-s2 repro --repo . --summary "login button does nothing"
```

Exit codes: 0, 1 no steps.

Paid: one model call.

### `ci-report`

Blame a CI failure after a run on the tasks that own the failing files.

```
factory-s2 ci-report --repo <dir> --run-id <id> --check "<CI check>" --log <file | -> [--file a.cs,b.cs | --task T-001] [--commit sha]
```

- `--log <file | ->`: the CI log (- reads stdin)
- `--file a.cs,b.cs | --task T-001`: narrow the blame
- --commit <sha>
- then: factory-s2 run --repair <run id>

Example:

```bash
factory-s2 ci-report --repo . --run-id first --check build --log ci.log
```

Exit codes: 0 recorded, 1 refused.

Writes one `ci_failed` ledger row per blamed task. Then `factory-s2 run --handover <h> --repo . --repair <run id>` re-runs only those tasks. See [running.md](running.md#ci-for-heavy-suites-then-a-bug-fix-run).

### `mutation-full`

Whole-solution Stryker.NET run on a merged run's commit. Report only.

```
factory-s2 mutation-full --repo <dir> --run-id <id> [--registry <dir>] [--base main]
```

- `--run-id <id>`: must be a closed (merged) run

Example:

```bash
factory-s2 mutation-full --repo . --run-id first
```

Exit codes: 0, 1 refused (run not closed).

Report only. Writes a `mutation_full` row. The time limit is `FACTORY_MUTATION_FULL_TIMEOUT_MIN` (default 120). Refused before `close` recorded the merge.

### `ux-review`

Take screenshots of the app for a handover and optionally have a model score them. Needs FACTORY_SCREENSHOT_CMD.

```
factory-s2 ux-review --repo <dir> --handover <dir> --run-id <id> [--judge ...] [--item ...] [--registry <dir>] [--threshold n]
```

- `--judge`: also score the shots with a model (paid, opt-in)
- `--item <id> --registry <dir>`: record an item_judge row for that item
- `--threshold <n>`: pass mark (default 3.5)
- `--judge-name <name>`: who is recorded as judge (default ux)

Example:

```bash
factory-s2 ux-review --repo . --handover h --run-id first
```

Exit codes: 0, 1 no screenshots or FACTORY_SCREENSHOT_CMD unset.

Opt-in `--judge` is paid. The judge's mean score becomes an `item_judge` row, a gradient that never decides Done.

### `compare-browser`

Compare browser runs of the same app.

```
factory-s2 compare-browser --repo <dir> --runs <ids>
```

- `--runs <ids>`: the runs to compare

Example:

```bash
factory-s2 compare-browser --repo . --runs a,b
```

Exit codes: 0.

Compares the CLI browser tool against the MCP one, from the acting turns in each run's ledger.

## Track work

### `digest`

What needs a person, what failed a gate, what is done, what waits.

```
factory-s2 digest --registry <dir> [--repo <dir>] [--base main] [--last-look <epoch ms>] [--wip 3] [--notify-state <file>]
```

- `--wip <n>`: work-in-progress limit
- `--last-look <epoch ms>`: what changed since
- `--notify-state <file>`: print NOTIFY only for new rows

Example:

```bash
factory-s2 digest --registry ../registry
```

Exit codes: 0, 1 failed rows or problems.

Rows are Needs decision, Failed a gate, Done and Waiting.

### `pull-plan`

What the scheduler would pull now and why the rest waits. Pulls nothing.

```
factory-s2 pull-plan --registry <dir> [--repo <dir>] [--base main] [--wip 3]
```

- --wip <n>

Example:

```bash
factory-s2 pull-plan --registry ../registry
```

Exit codes: 0.

Read-only.

### `metrics`

Throughput, lead time, human wait, deferrals, re-check rate, escapes.

```
factory-s2 metrics --registry <dir> [--repo <dir>] [--base main]
```

Example:

```bash
factory-s2 metrics --registry ../registry
```

Exit codes: 0.

Read-only.

### `budget`

Per-item token spend against the budget in .factory/policy.yaml.

```
factory-s2 budget --repo <dir> [--registry <dir>] [--no-report]
```

- `--no-report`: do not write item_budget rows

Example:

```bash
factory-s2 budget --repo .
```

Exit codes: 0, 2 an item is over budget (run then refuses it, exit 4).

Writes `item_budget` rows unless `--no-report`. A new `run` for an exceeded item is refused (exit 4).

### `budget-import`

Import prices and spend from a CSV or JSON file.

```
factory-s2 budget-import --repo <dir> [--prices <file>] [--spend <file>]
```

- `--prices <file>`: effective-dated prices
- `--spend <file>`: spend

Example:

```bash
factory-s2 budget-import --repo . --prices prices.csv
```

Exit codes: 0.

CSV or JSON, schema `schemas/budget-import.schema.json`. Effective-dated prices replace the catalog placeholders; spend feeds `budget.userMonthlyCost`.

### `router-stats`

What the run ledgers taught the model router, per model, role and size.

```
factory-s2 router-stats --repo <dir> [--role implementer] [--json]
```

- --role <name>
- --json

Example:

```bash
factory-s2 router-stats --repo . --role implementer
```

Exit codes: 0.

Successes, failures, mean tokens and cost per success (catalog prices) per model, role and size.

### `jira-mirror`

One-way ledger to Jira plan. Drift is flagged, never overwritten.

```
factory-s2 jira-mirror --registry <dir> [--snapshot jira.json] [--state <file>] [--apply [--comment] | --applied] [--no-flag]
```

- `--snapshot <file>`: Jira state
- `--apply [--comment]`: make the moves (needs JIRA_URL and JIRA_TOKEN)
- `--applied`: show what was applied
- `--no-flag`: do not flag drift

Example:

```bash
factory-s2 jira-mirror --registry ../registry --snapshot jira.json
```

Exit codes: 0, 2 drift, 1 no snapshot / no JIRA settings / failed moves.

One-way: the ledger to a Jira plan. Drift is flagged, never overwritten. `--comment` (with `--apply`) posts gate evidence as a comment; Jira Cloud only. See [running.md](running.md#jira-mirror).

### `intake`

Close a bug as an escape row (what the gates missed).

```
factory-s2 intake --registry <dir> --id BUG-1 --summary "..." --spec <file> --origin spec_gap|design_error|translation_error|gate_gap --ref <req|decision|task|gate> --gate "<gate>" [--strengthens <gate>] [--caught-by pipeline|scenario]
```

- --origin <kind>
- --ref <what>
- --gate "<new or strengthened gate>"
- `--caught-by pipeline|scenario`: (a scenario escape is always spec_gap)

Example:

```bash
factory-s2 intake --registry ../registry --id BUG-1 --summary "bad total" --spec tests/acceptance/x/AC-1.spec.ts --origin spec_gap --ref decision --gate "total check"
```

Exit codes: 0, 1 refused.

A scenario escape is always `spec_gap`.

## Rarely used

### `dispatch`

Print the teams and waves of a plan. No agents, no git.

```
factory-s2 dispatch --handover <h.json> --plan <plan.json>
```

- --handover <file>
- --plan <file>

Example:

```bash
factory-s2 dispatch --handover h.json --plan plan.json
```

Exit codes: 0, 1 invalid.

Prints the teams and waves, for example `wave 0: team-T-001 [T-001, T-004]`.

### `parity`

Record the next side of a legacy parity scenario at the clean HEAD.

```
factory-s2 parity --registry <dir> --item W-1 [--repo <dir>] [--designc <dir>] [--base-url <url>] [--adapter web|fixture:<file>]
```

- --item <id>
- `--base-url <url>`: the new app

Example:

```bash
factory-s2 parity --registry ../registry --item W-1
```

Exit codes: 0 pass, 1 fail, 3 could not run, 2 error.

Runs designc's recorder against the next side at the clean HEAD, appends `parity_result`, then runs `parity-decisions`. Work-VM runbook: [parity-runbook.md](parity-runbook.md).

### `parity-decisions`

Raise one open decision per scenario whose latest parity result failed.

```
factory-s2 parity-decisions --registry <dir>
```

Example:

```bash
factory-s2 parity-decisions --registry ../registry
```

Exit codes: 0 none raised, 2 raised.

One open A/B decision (build like legacy, or ask the product owner) per failed scenario.

### `gate-shadow`

Compare the QA gate's Jira policy with recorded decisions. Enforces nothing.

```
factory-s2 gate-shadow --cases <cases.json> [--repo <dir>]
```

- --cases <file>

Example:

```bash
factory-s2 gate-shadow --cases cases.json
```

Exit codes: 0, 2 disagreement.

Logs what the QA gate's `jira.transition` policy would allow or deny, and lists where it disagrees with the kit.
