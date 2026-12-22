# factory-s2 doctor no longer crashes on a folder it cannot read

Date: 2026-12-22

## What changed

- `factory-s2 doctor` (and `setup`, which uses the same detection) crashed with `UnauthorizedAccessException` when the current folder had a subfolder the user cannot read, for example when run in `/tmp`. The project detection in `CommandList.Detect` now skips folders it cannot read and still detects from the readable ones.
- No other folder scan on doctor's path had the problem.

## Why

Doctor is the first thing run when something is wrong; it must not fail on an unrelated folder.
