# Criteria that prove nothing: refused before the build, skipped is never a pass

Date: 2026-12-24

Builds on the designc change that writes a case with no assertion as `test.fixme` and freezes `acceptance-checks.json`.

## What changed

- The handover reads `acceptance_checks` (`AcceptanceChecksReader`, `Handover.AcceptanceChecks`). No key means unknown, not zero; a key naming a missing file, bad JSON, a wrong schema or a malformed case is a reader error.
- `run` refuses a handover where an in-scope criterion has a visible case with `assertions: 0`: exit 4, before any model call, naming the criterion, its cases and the fix in designc (`AcceptanceChecks.unproven`, `Core.UnprovenCriteriaRefusal`, wired in `Program.cs` beside the other refusals). `check` reports it as `ACCEPTANCE_WITHOUT_CHECKS`; an absent key is the warning `ACCEPTANCE_CHECKS_UNKNOWN`. Out-of-scope criteria never block.
- A skipped test is counted as skipped, never passed. `PlaywrightReport.Counts` reads per-test status; an acceptance run (integration verify, close, holdout) whose tests were all skipped is ledgered `unproven` (non-blocking) with `passed` / `skipped` counts. A skipped holdout file gives its screen `could_not_run`, through the screen-level result only. The page check, per-test p2p reading and JUnit reading were checked and already ignore skipped tests; tests now pin that.
- A p2p row whose only results are `unproven` is recorded `unproven` instead of `passed` (`P2pOutcome.decide`), still non-blocking. `explain` shows it as `p2p unproven`.
- New fixtures from the designc contract: `handover-acceptance-checks.json` and its schema, taken from designc commit `73ad59f`. The older fixtures stay.
- "Still works": the visible frozen specs run once on the untouched base branch in the background while the planner drafts (`AcceptanceBaseline`, started beside the baseline probe, awaited before the first wave). `PlaywrightReport.Tests` reads results per test by file and title. At integration verify `StillWorks.compare` labels a test that passed at both ends and names a criterion whose every passing proving test is one of those. Shown in `explain` and in the PR text. A baseline that cannot run, leaves no report or exceeds ten minutes is unknown, said once, and never fails the build. Resume reuses `acceptance-baseline.json`. A new ledger kind `acceptance_baseline` carries the duration; it is not a verify row, so a red base is never read as a failed check. A report status other than `expected` or `flaky` is no longer counted as a pass. A criterion with `cases: []` is not refused: designc lists visible cases only, so it can mean all its cases are holdouts.

## Not changed

- A frozen acceptance test that already passes on the base is still allowed; it is now labelled (see What changed).
- The refusal is not in the planner stage: that stage ends a run with exit 1, and this one is exit 4 like the budget and approval refusals.
- `contracts.lock.json` keeps its single pinned designc commit; the new fixtures are re-pinned after the designc change is on that pin.

## Why

A practice build passed four cases that had no assertion, so nothing proved them. The gap is now stopped before spending anything, and no reader can turn a skip into a pass.
