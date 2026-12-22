# factory-s2 explain: why did the run stop

Date: 2026-12-22

## What changed

- New `factory-s2 explain [run-id] [--repo <dir>] [--save] [--json]`. Read-only: no model, network or docker. Prints outcome, why, what to do next, a per-task timeline and raw file paths. No run id means the latest run in the repo (it says so). `--save` writes `explain.md` in the run folder. `--json` prints the structured result.
- Works on runs still in progress and on ledgers with a cut last line.
- Failed, parked or cancelled runs print `To see why: factory-s2 explain <id>` (with `--repo <path>` when the repo is not the current directory).
- The registry `run_ended` row for such runs carries the result as `payload.explanation` (`version`, `cause`, `fix_in`, `summary`, `task`, `evidence`, `next`, `timeline`, `files`). It is capped at about 6 KB, has no absolute paths, and shows holdout checks as pass/fail only. If building it fails, the row is written without it.
- The explanation is built only from ledger rows up to the end row, so projecting the same run again gives the same event id.

## Why

Finding out what happened meant reading the raw ledger by hand. The causes are fixed rules over recorded rows; when none fits, the output says the cause is not recognised and shows the last rows instead of guessing.
