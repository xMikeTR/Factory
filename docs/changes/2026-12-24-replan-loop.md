# One re-plan per failed verify; budget failures give the right advice

Date: 2026-12-24

## What changed

- After two failed verifies the heuristic asked for a plan turn every turn until the turn budget ran out, so the third verify never ran. A task now gets at most one plan turn per failed verify, whatever configurator decides (including the HTTP router). The next turn acts, on the frontier tier when the last verify failed. The override is ledgered (configurator row, decider `harness`).
- "Planned since the last verify" is read from the ledger each turn, so a resume keeps it. A verify, a review sending the task back, a return to the test author, guidance, or a reopen clears it. A plan turn that was killed or only asked a question does not count. `TurnContext.PlannedSinceVerify` is not sent to the router.
- A task that failed with `TurnBudgetExhausted` or `VerifyBudgetExhausted` can be re-run with the same `--run-id` and a higher `FACTORY_MAX_TURNS` or `FACTORY_MAX_VERIFY_ATTEMPTS`. It carries on and keeps its uncommitted changes (covered by a test through the real resume path).
- The checkpoint message and `explain` (causes `turn_budget`, `verify_budget`) now say that, instead of "fix the design on change/..., re-send, approve the new head".
