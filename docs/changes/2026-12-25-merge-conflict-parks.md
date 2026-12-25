# A merge conflict parks the run instead of failing it

Date: 2026-12-25

## What changed

- Two branches of a run that change the same lines used to end the run `failed` (exit 1) with git's own text: a team branch into integration (`MergeTeamAsync`), or an owner task's fix into the page task's team worktree (`MergeTeamIntoAsync`). Now the merge is aborted (no merge state is left), and a real content conflict ends the run `parked` (exit 3) with no failed task, no unit gate and no checkpoint.
- Only a content conflict parks: it is told from any other merge failure (a missing branch, a lock, a broken repository) by the unmerged paths, read before the abort (`git diff --diff-filter=U`), never by git's wording. Anything else is still thrown as the failure it is.
- The park says which two branches clash, which files, the folder to work in, and the steps: `git merge <branch>` there, fix the files, `git add` only those, `git commit --no-edit`, then resume the same `--run-id` (finished tasks are not redone). A resume without that merge parks again with the same reason. The page task's uncommitted work, set aside during an owner fix, is put back before the park.
- A `dispatch` row with outcome `merge_conflict` (branches, folder, files, the message) is written once per attempt; `explain` reports cause `merge_conflict`. No new ledger kind or setting. Other teams of the wave end as for any parked team (a failed team is named, a needs-decision is raised once).
- Nothing is auto-resolved and nothing goes to a model.

## Why

A conflict means something wrote outside its declared scope. It is a person's call, and the work on both branches is intact, so it should be a resumable stop, not a crash.
