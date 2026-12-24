# Criteria that prove nothing: refused before the build, skipped is never a pass

Date: 2026-12-24

Builds on the designc change that writes a case with no assertion as `test.fixme` and freezes `acceptance-checks.json`.

## What changed

- The handover reads `acceptance_checks` (`AcceptanceChecksReader`, `Handover.AcceptanceChecks`). No key means unknown, not zero; a key naming a missing file, bad JSON, a wrong schema or a malformed case is a reader error.
- `run` refuses a handover where an in-scope criterion has a visible case with `assertions: 0`: exit 4, before any model call, naming the criterion, its cases and the fix in designc (`AcceptanceChecks.unproven`, `Core.UnprovenCriteriaRefusal`, wired in `Program.cs` beside the other refusals). `check` reports it as `ACCEPTANCE_WITHOUT_CHECKS`; an absent key is the warning `ACCEPTANCE_CHECKS_UNKNOWN`. Out-of-scope criteria never block.
- A skipped test is counted as skipped, never passed. `PlaywrightReport.Counts` reads per-test status; an acceptance run (integration verify, close, holdout) whose tests were all skipped is ledgered `unproven` (non-blocking) with `passed` / `skipped` counts. A skipped holdout file gives its screen `could_not_run`, through the screen-level result only. The page check, per-test p2p reading and JUnit reading were checked and already ignore skipped tests; tests now pin that.
- A p2p row whose only results are `unproven` is recorded `unproven` instead of `passed` (`P2pOutcome.decide`), still non-blocking. `explain` shows it as `p2p unproven`.
- New fixtures from the designc contract: `handover-acceptance-checks.json` and its schema, taken from designc commit `73ad59f`. The older fixtures stay.

## Not changed

- The "still works" label for an acceptance test already green before the work, and the warning when every test proving a criterion is "still works". The red run runs each task's own checks and judges them by exit code; it already refuses a task whose checks all pass before the work. Frozen acceptance specs are not run per test before the work, so there is no data to label from. It needs a baseline run of the specs, which is a separate change.
- The refusal is not in the planner stage: that stage ends a run with exit 1, and this one is exit 4 like the budget and approval refusals.
- `contracts.lock.json` keeps its single pinned designc commit; the new fixtures are re-pinned after the designc change is on that pin.

## Why

A practice build passed four cases that had no assertion, so nothing proved them. The gap is now stopped before spending anything, and no reader can turn a skip into a pass.
