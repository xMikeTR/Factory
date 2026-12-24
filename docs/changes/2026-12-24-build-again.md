# Build again after a stopped run, replace the Factory's own old acceptance test, private diff index

Date: 2026-12-24

## What changed

- **A new run id can continue a change branch an older run still has checked out** (`GitWorkspace.EnsureIntegrationAsync`). If the older run is not alive, its integration worktree is detached (`git checkout --detach`, same commit, files untouched), which frees `change/<name>` for the new run. Nothing is deleted or reset; the commits stay on the branch and uncommitted files stay in the old folder. The older run can no longer be resumed: `--run-id <old>` now stops with a message naming the run that took over and any unsaved files in its folder. A run that is still running (it holds `runs/<id>/run.lock`, `RunLiveness`) is refused by name. A branch checked out in a folder that is not a Factory run folder (your own checkout) is refused, naming the folder. A folder deleted by hand is pruned.
- **The Factory's own earlier acceptance test no longer blocks a new run** (`AcceptanceSeed.SeedAsync`). The committed file is replaced only when git history shows the Factory wrote it: a commit whose subject is `factory: seed acceptance specs for <run>`, touching only `tests/acceptance/`, whose blob equals what is committed now, with no uncommitted change. This reads git only, so a repo built on another machine is recognised. Squash merges, later edits, shallow clones and a file the Factory never wrote are refused before the build starts, naming the file and what to do. A replacement is written to the ledger as `acceptance_replaced {paths, reason}`. Line endings do not matter: the comparison uses git's objects and status.
- **Parallel task diffs use their own index** (`TaskDiffAsync`, `TaskChangesAsync`). Each call copies the index to a temporary file (`GIT_INDEX_FILE`), runs `add -A -N` and `diff` there and deletes it, so the shared index is never written and `index.lock` collisions are gone.

## Limits

- The acceptance evidence is the commit subject and its path set; a person can forge both. The Factory sets no identity of its own, so identity is not used.
- A run from a Factory older than this change has no `run.lock` and reads as not alive.
