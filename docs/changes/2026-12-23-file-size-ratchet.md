# File-size ratchet

Date: 2026-12-23

## What changed

- A new quality check, `file_size`, ratchets the lines of every hand-written source and test file a task changes (.cs, .fs, .ts, .tsx, .js and the like). Limit 1000 lines by default. A new file over the limit fails; a file at or under it at the integration branch may not cross it; a file already over it may not grow (it may shrink or stay equal). A rename found by git keeps the old file's size as its baseline.
- Not measured: generated files (the existing generated list and marker), lock files, vendored and build folders, `.d.ts` and minified files, data fixtures.
- Mode `block` (default), `report` or `off`, set by `quality.fileSize` / `quality.maxFileLines` in the policy file or by `FACTORY_FILE_SIZE_MODE` / `FACTORY_MAX_FILE_LINES`. Setup wizard section `file-size` (`--file-size-mode`, `--max-file-lines`), `config show`, `config set` and a `doctor` line.
- The block message names the file, its lines, the limit and its size at base, and tells the agent to move a cohesive part into its own file beside it, not to squeeze lines or delete tests. If no write path covers a sibling it says to raise a decision.
- The task brief states the limit before the agent writes and lists the in-scope files at or near it (90% or more) or over it. The `check_quality` tool reports it too.
- The rule is pure code in Factory.Core (`FileSize`), with unit tests. The task loop's quality methods moved to `TaskLoop.Quality.cs` so `TeamRunner.cs` got smaller, not larger.
- The UI registry no longer says overlays are built inside the page file. It now says overlays are components the page renders, in the page's file or in a component file beside it, that the file-size limit applies either way, and that they have no route or machine of their own. Where they live is left to the task.
- The planner prompt prefers folder or stem globs for write paths so a split is allowed; the implementer prompt names the limit.
- Plan check: a task that writes one exact-path file at 90% of the limit or more, with no write path for a new file beside it, is refused before any model call (`SplitHasNowhereToGo`), with the fix named: a folder or stem glob in the same code area. The write rules themselves are unchanged; the planner widens the path, not the gate. The refusal is raised only when some code area of the task's elements covers a sibling name, so the planner can fix it. When the design's own code area is one exact file (or a glob with no sibling), no plan could pass, so the plan is let through, the task brief already lists the file as near the limit and tells the agent to raise a decision, and the run ledger gets one `plan_validate` row with outcome `file_size_code_area_too_narrow` naming the task and file.
- A skipped folder or suffix name exempts only a file that was already there under that name at base. A new file, or one moved into `vendor/`, `fixtures/`, `generated/` and the like, is measured.
- UI mutants are applied in the file that holds the element, following the page's relative imports, so a split page is mutated in its child files; the `ui_mutants` row lists the files covered, and a mutant whose element is in none of them says how many files were searched. How a page is split is not decided here.
- Baseline and new line counts use one rule; tested with and without a trailing newline, CRLF, an empty file and exactly 1000 / 1001 lines.

## Why

The gate only ratcheted per function, so files kept growing past what a person or an agent can hold in view. A ratchet stops the growth without forcing a mass rewrite of files already over the limit.
