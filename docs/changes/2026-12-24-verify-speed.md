# Verify speed: p2p per test, fail-fast red checks, stash check reuse

Date: 2026-12-24

## What changed

- p2p leaves out the generated page tests of the pages the task itself writes (`vitest related --exclude`; `UiPageTests.Excludes`). Every other affected test stays. The generated `*.paths.page.test.tsx` of a page now runs in the verify of the task that is the page's sole last writer (`VerifyRunner.PagePathsAsync`, ledger stage `ui_page_paths`, outcome `ui page paths`), so coverage is moved, not dropped; integration still runs it.
- A red baseline no longer switches the whole p2p check off when per-test results can be read (vitest JSON report, `P2pResults`). The task's run is judged against what PASSED on the baseline: a test that passed there and is red now, or a suite with a passed test there that does not load now, is a regression (`failed`). A test red on both sides is ignored and listed (`already_red`). Any other red (the suite did not load on the baseline, or the test did not exist) is not a regression and is listed as `new_red`. The baseline row keeps the red keys, a short digest per passed key and the files with a passed test (`failed_tests`, `passed_digests`, `passed_files`); a row without them, a runner whose results cannot be read, or a red run with no per-test report or a timeout on an already red command stays as before (exit code, or no block) with the reason in `per_test_unavailable` / `unproven`. File names are made relative to the directory the runner itself printed inside the sandbox, so a path map that is not the identity (Windows with podman) and a symlinked worktree give the same keys on both sides. Lists in a row are capped at 50 with the count.
- The p2p row lists the globs it left to the page check (`left_to_page_check`). The generated page, paths and scenarios tests of a page run in the integration page check (`UiPageCheck`, the whole `ui-page` project); replay tests are written by the replay tool and are not part of a run's repo.
- `red_run` and `stash_check` stop each check at its first failing test (`vitest --bail=1`, `playwright test --max-failures=1`; `FailFast.apply`, recognised runner commands only). Every named check still runs and reports its own verdict; environmental and refused results are classified as before. The verify row lists the checks run this way (`bailed`). Green verify, p2p and integration never bail.
- A `stash_check` answer is reused (`StashCheckReuse`, ledger stage `stash_check_reuse`) only when the stashed tree, the task's checks (commands and test files) and the lockfiles are identical by content hash. An environmental, refused, timed out or empty result is never reused; when the identity cannot be computed the check runs.

## Not changed

- Mid-test Vite dependency re-optimise: the cause is a stale `node_modules/.vite` cache that the dev server does not rescan, so the first request of a page importing a new dependency reloads the page. It happens inside the app's own Playwright specs and dev server config, so the fix belongs in the app's generated Vite config (see the change proposal in the PR), not in the Factory.
- `npm install` per sandbox: left out; it sits in the restore window gate.

## Why

A live build took 27 minutes; about 12.5 of them were page tests that were bound to fail (p2p baseline 383 s, two stash checks of about 122 s) and one red baseline test hid every possible regression.
