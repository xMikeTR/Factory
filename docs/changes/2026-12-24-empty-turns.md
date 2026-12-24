# Empty turns: no test author without testWrites, per-phase stall count, refusals off the call cap

Date: 2026-12-24

## What changed

- A task with no `testWrites` gets no test-author model turn. The run goes straight to the red run, which must still fail before the implementer starts. The skip is ledgered (configurator row, outcome `SkipTestAuthor`). Any later route back to the test author for such a task (red run passes, implementer hands tests back, review, mutation, stash check) stops the task with a plain message naming the checks, instead of looping or reporting "not making progress".
- The no-change stall counter restarts when the pen passes between test author and implementer. Two turns in a row of the same role without a change still abandon the task.
- Refused calls (policy or tool refusals) no longer spend the 15-call cap. They have their own bound of 10 per turn (`TurnBudget`); the turn row says `refusal_capped` and `refused_calls`, distinct from `capped`. `RepeatRefusalCap` is unchanged.
- A turn that ended at a cap with nothing written is not treated as done and is not verified. The implementer's next brief says its last turn ended with nothing written and to write first. With work on the worktree, behaviour is as before.
- A refused `run_command` that only looks at files points at `list_files` and `read_file`. The allow-list is unchanged.
- A review of a task with no testWrites cannot send weak tests to a test author, and the task is not thrown away. `ReviewResult.TestsFrozen` (ledger field `tests_frozen`, absent means false) tells Core: weak tests together with other blocking findings go to the implementer (the weak ones stay open on the task and are listed in its brief as not its to fix); only weak tests parks the task like exhausted review rounds, with the same options (accept with a note, reject, send back with guidance; guidance goes to the implementer and buys fresh rounds), and the question says the tests are frozen and must be changed in the design. A restart finds it parked and asks the same question.
- A frozen-tests task killed after the skip row, after the tests were authored, or after a timed out red run (answered by a decision) resumes and goes on.
