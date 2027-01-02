# Running, reviewing and merging

How a run works, how to start one, and what happens after it. Back to the [README](../README.md).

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
| **Integration verify** | The whole suite, PObserve and the frozen acceptance specs run on the integrated branch | Plain code. A skipped test (`test.fixme`) is never a pass: a run that only skipped is recorded `unproven` |
| **Merge** | A PR is opened. By policy it stops at review, merges on green, or asks for approvals | The merge policy and a human; the factory never merges in review mode |
| **Close** | You record the merge; S2 re-checks the merged commit and closes the handover in the registry | Plain code |

Work arrives as **work items** from Designc. A person pulls an item (`item_pulled` is human-only); S2 never starts one by itself.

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

## New projects and run results

A brand-new project needs no repository first: when `--repo` is missing or an empty folder, `run`
creates it as a git repository with one empty baseline commit on the base branch (a repository
with no commit gets the same baseline). A folder that holds files but is not a git repository is
refused and left untouched.

Every run leaves `.factory/runs/<id>/result.json` (`run`, `status`, `reason`, `exitCode`, `at`) saying
how the last attempt ended, on every exit path: the workflow's own status (`ready_for_review`, `merged`, `parked`,
`failed`, `integration_failed`, `error`, ...), `refused` (budget, nothing to repair), `no_result`,
or, with `exitCode` null, `rejected` (a deterministic check), `cancelled` (Ctrl+C) and `failed` (a
crash, with the exception type). A resume replaces it.

## Reruns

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

## Regeneration

Regeneration drill: change the design (a decision, a relationship, a contract, a criterion, anything in the handover), re-freeze it, and run again
`--since` the run that built the previous freeze, from a base that has its merged work:

```bash
dotnet run --project src/Factory.S2 -- run --handover <re-frozen handover> --repo <target repo> --since <previous run id>
```

The run reuses the previous plan (re-stamped with the new freeze and re-validated; if it no
longer fits, the planner redrafts). `Regeneration.between` compares every handover field and
names the tasks each change reaches:

| Changed | Tasks that re-run |
|---|---|
| A decision | Tasks covering it, or touching an element it binds (before or after) |
| An element (code areas, risk, why, gaps, repo, kind) | Tasks on that element |
| A relationship design or interface | Tasks on either end |
| Dependencies | Tasks on the element whose allow list changed |
| API contract text | Tasks on elements with an interface in that file |
| Acceptance criteria, specs, scenarios, tests, screens, property tests | Tasks on the element each names |
| An invariant with a scope | Tasks on the elements in scope |
| Anything not tied to an element (design tokens, unscoped invariants, protected paths, event vocabulary) | Every task |

If a change cannot be tied to an element, every task re-runs: unsure means re-run. The same
design frozen again re-runs nothing. Dependents of a re-run task do not re-run unless a change
touches them.

The earlier plan is not reused (the planner redrafts and every task runs) when the work item,
change or scope differs, when an in-scope element with code areas is added or removed, or when
one changed and no task covers it. The run prints a `redraft: <reason>` line for each.

Every other task is ledgered `carried` and not run. Each re-run prints one line, for example
`T-003 re-runs: relationship changed: timeout on Weather Feed Adapter -> Weather Vendor`. The
`regenerate` plan row and `.factory/runs/<id>/regeneration.json` record the diff, including
`reasons` (`input`, `id`, `tasks`); a file from an earlier Factory without `reasons` still
loads. Integration verify still runs the whole suite.

## Criteria that prove nothing

designc writes a case it has no assertion for as `test.fixme`, which Playwright reports as skipped, and lists each case's assertion count in `acceptance-checks.json` (handover key `acceptance_checks`).

- `run` refuses, before any model call and with exit 4, a handover where a criterion in this run's scope has a case with no assertion. The message names the criterion and its cases. The fix is in designc: Send off pane, "Draft the missing checks", then freeze again. A criterion outside the run's scope does not block. A resumed run (stored plan) is not refused again.
- A handover without the key (older designc) is not blocked; `run` and `check` say once that it does not record which cases have checks. A key that names a missing or unreadable file is an error.
- A skipped test is never counted as passed. An acceptance run (integration verify, close) where every test was skipped is ledgered `unproven` and never blocks; a skipped holdout file shows its screen as `could_not_run`, with no title or path. A p2p row whose only results are `unproven` is also recorded `unproven`.
- A frozen acceptance test that already passes before the work is allowed. The visible frozen specs run once on the untouched base branch (a throwaway checkout, in the background while the planner drafts; nothing waits for it). At integration verify a test that passed there and passes at the end is labelled "still works", and a criterion whose every passing test is "still works" is named in a warning, in `explain` and in the PR text under "Acceptance tests". It never blocks. If the baseline run could not run, left no report or timed out, the run says once that it is unknown and labels nothing. A red test on a page that does not exist yet is the normal result and says nothing. Holdouts are not part of it. A resume reads the stored result (`acceptance-baseline.json` in the run folder) instead of running again; its duration is in the `acceptance_baseline` ledger row. There is no setting for it.
- A committed frozen spec that differs from the new run's is replaced only when the repo shows the Factory wrote exactly those bytes: the seed record committed beside it (`<spec>.seed.json`, written with the spec and surviving a squash merge; its hash must match the committed content and nothing may be uncommitted), or, for a file with no record, a git history made only of `factory: seed acceptance specs for <run>` commits that touched only `tests/acceptance/`. The replacement is ledgered `acceptance_replaced`. Any other difference, an edited file or a record that does not fit stops the run before the build, naming the file. A record can be edited by a person like any file: it guards against accidents, not forgery.

## A page fault in another task's file

A page or popup task is told the page rules (inline style, raw values, raw elements, uncatalogued components, ids and placements) in its brief; the lines come from `Core/UiPageRules.fs`, the same place as the check. A popup file is also checked in the task that wrote it. The popup's task is also told, per popup, the role its outermost element needs from `host.mode` (modal: `role="dialog"` with `aria-modal="true"`; anchored: `menu`, `listbox` or `dialog`; the approved outline shows contents only, so the role is required, also when the backdrop is left out, and is not added twice when a pack component or template layout provides it), and the check fails early with rule `popup-role` naming the popup, file and role when the file has none. The check judges only the popup's own component file, and only when the element that component returns is a plain lowercase HTML tag (a native `<dialog>` included) with no spread and the file sets no `role` anywhere; a component or fragment as root, a conditional root, a helper file, or a spec without `host.mode` stays silent. When the page task fails the static page check only because of files it may not write, and a task that already passed wrote them, that task is reopened once with the findings as feedback (ledger row `task_reopened`, shown in `explain` as "sent back"); the page task keeps its work and its verify attempt. If the fault is still there after that, the page task parks with a question naming the file, the owner and the rule. No setting.

Where a popup lives: with a planned popup layout the file is decided once per run from the base branch of the repo that owns it, gets its own task, and is checked by four rules (`popup-missing`, `popup-misplaced`, `popup-imports-page`, `popup-imports-popup`); `ui.layout: "own"` turns it off. See `docs/ui-contract-verify.md`, "Popup files (layout)".

## Merge policy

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

## Review, close and merge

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

The console question (no PR host, or a dry run) is the only merge step that needs a terminal. Answer `merged <your name>` once you
have merged and approved; anything else ends the run `not_merged` (exit 1). If there is no terminal (input redirected and already
ended), nobody was asked, so the run is not a failure: it parks (`parked: awaiting_merge <url>`, exit 3, an `awaiting_merge` row on
the Merge ledger kind naming the integration commit) and the message says the build passed, nothing was merged, and the command to
run where you can type. That resume, when the integration branch is still at the same commit, goes straight to the merge question
and does not run the full check again. Any other resume verifies as before.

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

## Check a handover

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
| `API_CLIENT_NOT_GENERATED` | warning | A screen's arrow to the API names no operation (or a scenario uses an operation no arrow names), so no API client is generated and agents write it by hand (skipped when `FACTORY_CODEGEN=off`) |
| `STALE_HANDOVER` | warning | The registry holds a newer frozen handover of the same item (`run` refuses it unless `--allow-stale-handover`) |

## Split repos

An app in two repositories: freeze a handover whose elements carry `repo` (`Api` / `Ui`, set in designc with `d.repo`), then give the run both: `run --repo Api=../api --repo Ui=../ui`. The first is primary. A task works in one repo (its repo is derived from its elements, never planned). Plan validation rejects a task whose elements span repos (`MixedRepoTask`), an element repo the run was not given (`UnknownRepo`), and a dependency cycle through the other repo among tasks whose writes overlap (`CrossRepoCycle`), because the dispatcher would have to merge them into one team and a team never spans repos. With OpenAPI files pinned in the handover (`contracts_api`) Api and Ui tasks run in parallel; with none, every Ui task waits for every Api task.

## Jira mirror

Ledger to Jira, never the other way. Each work item's state is compared with its Jira issue (found by the item's requirement key): a move is planned, an issue already in sync is left alone, and **drift (a human changed the issue) is flagged as `item_awaiting_human`, never overwritten**.

- **Dry-run by default.** Nothing is written without `--apply`.
- **Source:** `--snapshot jira.json` (offline) or `JIRA_URL` plus `JIRA_TOKEN` (and `JIRA_USER` for Basic auth; without it the token is sent as a Bearer PAT). Jira Cloud REST v3 only; there is no Data Center variant.
- **`--apply --comment`** also posts the evidence after each move: the work item and run, the commit, and the latest result per gate. A pass with uncommitted changes is marked "not evidence". A failed comment is reported and does not undo the move. `--comment` without `--apply` prints the comment it would post.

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
