# Run faults: usage limit, restore race, worktree race, explain noise

Date: 2026-12-23

## What changed

- Usage limit: a model account that has run out of usage (`you've hit your limit`, `usage limit reached`, matched narrowly at the start of the error text) is a `ModelUsageLimitException`. The run stops as `parked` (exit 3): no failed attempt, no task blamed, no unit gate or checkpoint. A `usage_limit` ledger row and the `ended` detail carry when it resets, that nothing is lost, and the exact resume command (built from the `run_started` row). `explain` has the cause `usage_limit`.
- Usage limit, follow-up: a limit hit by one team of a wave now names, in the park message, any sibling team that failed or needs a decision (a needs-decision is raised at park, once). A limit outside a team (planner, reviewer, merge) used to be turned into an `error` by the workflow host; it is now rethrown, parks the run, and writes the `usage_limit` row once with the real resume command. A limit reported only on stderr by a non-zero exit of the model process is recognised. The `context` row decision moved to `ContextRecording.Outcome`.
- Restore race: two sandboxes started at once on one worktree (for example the current-tree and quality checks) each ran `npm install` in the same `node_modules`, which fails with ENOTEMPTY. Restore and rebuild now run one at a time per worktree (`WorktreeLocks`); the second finds the first one's result current. A task still restores once per sandbox it starts; this is not reduced.
- Worktree race: `git worktree add`, `remove` and `prune` on one repository are serialised (`WorktreeGate`), keyed by the git common dir, in-process and across processes (a lock file in the common dir). The existence check is repeated inside the lock. Covers `GitWorkspace`, the ui preview and replay runners, and registry approval. It is never held together with the merge lock. `explain` names the failure `worktree_race`.
- `explain` and ledger: a first reply that was unreadable but recovered on retry reads "recovered on retry" and is not shown as the last reply; a run with no context source writes no `context` row per phase per task; a request failure is called "neither listed nor in a scenario" only when a per-request row says `unlisted request` (never-called and wrong-shape requests get their own next step); the `verify` row keeps the last 2000 characters of a failed check's output (`Tail`) and `explain` shows the last lines.

## Why

Each was seen in a live build: a usage-limit message treated as a task failure, an ENOTEMPTY from concurrent installs, a whole run lost to a git-internal race, and `explain` output that hid or misstated the cause.

UiMutantCheck and UiHoldoutCheck were checked and left alone: they run once on the integrated branch after every team has merged, so no sibling can move their baseline (the branch-point baseline applies only to per-task comparisons).
