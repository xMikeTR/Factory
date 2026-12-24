# Popup-aware static page check, run in the page task's verify

Date: 2026-12-24

## What changed

- The static page check (`UiCodeCheck`) judged a page file against its own spec only, while the page writer's brief says the popup specs are built inside that file. Every popup control id was `unspecified-id`, and a `cancel` shared by two popups was `duplicate-id`, so a page that followed the brief could not pass. The check now takes the specs of the hosted popups (`UiCodeCheck.checkPage`; `check` is kept for a page without popups and behaves as before). The id rule and its limits are in `Core/UiPageIds.fs` and docs/ui-contract-verify.md ("Pages with popups"): an id declared by k specs may appear at most k times and at least once.
- Popup markup may be in the page file or in files it imports (followed through relative imports); only files holding a literal `data-ui-id="x"` are judged.
- The same check runs in the verify step of the task that finishes the page (`UiPageStatic.TaskOutcome`, outcome `ui page code`), so findings return as retry feedback instead of only failing the run at the end. Checked only for the sole last writer of the page file, and a missing placement is left to `UiGuard`'s decision at that step; the integration check remains the backstop.
- A code failure now blames the tasks that write the page file; the tasks linking the screen's element are blamed only when no task writes it.
- A screen with code findings says that the request check was not run and why (failure text, `verify` row `skipped`, `explain-run`). `explain-run` also lists the findings and blamed tasks of a failed `ui:<screen>` check.

## Why

A live run built a page with three popups that could never pass the final check, the failure came after all work was done, and it was recorded against every task.
