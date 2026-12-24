# File-size ratchet

Date: 2026-12-23

## What changed

- A new quality check, `file_size`, ratchets the lines of every hand-written source and test file a task changes (.cs, .fs, .ts, .tsx, .js and the like). Limit 1000 lines by default. A new file over the limit fails; a file at or under it at the integration branch may not cross it; a file already over it may not grow (it may shrink or stay equal). A rename found by git keeps the old file's size as its baseline.
- Not measured: generated files (the existing generated list and marker), lock files, vendored and build folders, `.d.ts` and minified files, data fixtures.
- Mode `block` (default), `report` or `off`, set by `quality.fileSize` / `quality.maxFileLines` in the policy file or by `FACTORY_FILE_SIZE_MODE` / `FACTORY_MAX_FILE_LINES`. Setup wizard section `file-size` (`--file-size-mode`, `--max-file-lines`), `config show`, `config set` and a `doctor` line.
- The block message names the file, its lines, the limit and its size at base, and tells the agent to move a cohesive part into its own file beside it, not to squeeze lines or delete tests. If no write path covers a sibling it says to raise a decision.
- The task brief states the limit before the agent writes and lists the in-scope files at or near it (90% or more) or over it. The `check_quality` tool reports it too.
- The rule is pure code in Factory.Core (`FileSize`), with unit tests. The task loop's quality methods moved to `TaskLoop.Quality.cs` so `TeamRunner.cs` got smaller, not larger.
- The UI registry no longer tells agents to build an overlay inside the page file: each overlay is its own component file beside the page and imported by it, unless the task writes do not cover a sibling.
- The planner prompt prefers folder or stem globs for write paths so a split is allowed; the implementer prompt names the limit.
- Plan check: a task that writes one exact-path file at 90% of the limit or more, with no write path for a new file beside it, is refused before any model call (`SplitHasNowhereToGo`), with the fix named: a folder or stem glob in the same code area. The write rules themselves are unchanged; the planner widens the path, not the gate.
- A skipped folder or suffix name exempts only a file that was already there under that name at base. A new file, or one moved into `vendor/`, `fixtures/`, `generated/` and the like, is measured.
- UI mutants are applied in the file that holds the element, following the page's relative imports, so a split page is mutated in its child files; the `ui_mutants` row lists the files covered, and a mutant whose element is in none of them says how many files were searched. How a page is split is not decided here.
- Baseline and new line counts use one rule; tested with and without a trailing newline, CRLF, an empty file and exactly 1000 / 1001 lines.

## Why

The gate only ratcheted per function, so files kept growing past what a person or an agent can hold in view. A ratchet stops the growth without forcing a mass rewrite of files already over the limit.
