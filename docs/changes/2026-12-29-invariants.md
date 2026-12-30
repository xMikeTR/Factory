# Model-owned taste rules: invariants

Date: 2026-12-29

## What changed

- A handover may carry `invariants.json` (`designc.handover.invariants/1`): `{id, severity hard|soft, rule, why, fix, scope}`. A missing key means none. The reader refuses an unfrozen file, another schema, a duplicate id, a bad severity, a rule off the menu, or a scope naming an unknown element.
- The rule menu is closed. It has one rule, `structured-logging`: a log call whose message is built from a string is a finding (C#, F#, TS/JS; other languages find nothing). Detection is line-based and conservative.
- Ratchet as for the allow list: findings already on the base branch are debt; new hard findings fail; soft ones are advisory.
- Plugs into the verify gate (stage `invariants`), `check_quality` and `factory-s2 arch check` (text, `--json` `invariants`, baseline `invariants.debt`). Exit codes are unchanged (0, 1, 2).
- Invariants share the allow list's mode (`quality.allowList`, else `quality.mode`); off skips, report ledgers only, block fails the task on new hard findings.
- `InvariantGate.ForFile` is the hook for a per-file check.
