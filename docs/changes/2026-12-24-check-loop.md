# check_quality can no longer loop

An implementer turn could call `check_quality` (exempt from the tool-call cap) without end on unchanged code, and each call repeated sandbox restores.

- Unchanged code (real worktree state, including edits through run_command) is not checked again: the previous answer comes back with the way out (`declare_done`).
- Bounds per turn: 3 checks in a row on unchanged code end the turn (`repeat_capped`); 30 exempt calls end it (`exempt_capped`). Both go on to verify like a capped turn and are ledgered on the turn row and the tool_call row. The run explainer names them.
- Sandbox setup time no longer counts towards the 3 s check budget; it has its own 60 s limit. A fast check skips a restore whose package inputs are unchanged; verify restores as before.
- The tool_call row of `check_quality` carries a bounded `answer` (600 characters).
- Old ledgers read as before: only new optional fields and outcomes were added.
