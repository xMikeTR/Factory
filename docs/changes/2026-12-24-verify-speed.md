# Verify speed: p2p per test, fail-fast red checks, stash check reuse

Date: 2026-12-24

## What changed

- p2p leaves out the generated page tests of the pages the task itself writes (`vitest related --exclude`; `UiPageTests.Excludes`). Every other affected test stays. The generated `*.paths.page.test.tsx` of a page now runs in the verify of the task that is the page's sole last writer (`VerifyRunner.PagePathsAsync`, ledger stage `ui_page_paths`, outcome `ui page paths`), so coverage is moved, not dropped; integration still runs it.
- A red baseline no longer switches the whole p2p check off when per-test results can be read (vitest JSON report, `P2pResults`). A test green on the baseline and red now is a regression (`failed`); a test already red on the baseline is ignored and listed in the `p2p` row (`already_red`). A runner whose results cannot be read keeps `baseline_red` and the reason is recorded (`per_test_unavailable`, `p2p_baseline` `per_test`).
- `red_run` and `stash_check` stop each check at its first failing test (`vitest --bail=1`, `playwright test --max-failures=1`; `FailFast.apply`, recognised runner commands only). Every named check still runs and reports its own verdict; environmental and refused results are classified as before. The verify row lists the checks run this way (`bailed`). Green verify, p2p and integration never bail.
- A `stash_check` answer is reused (`StashCheckReuse`, ledger stage `stash_check_reuse`) only when the stashed tree, the task's checks (commands and test files) and the lockfiles are identical by content hash. An environmental, refused, timed out or empty result is never reused; when the identity cannot be computed the check runs.

## Not changed

- Mid-test Vite dependency re-optimise: the cause is a stale `node_modules/.vite` cache that the dev server does not rescan, so the first request of a page importing a new dependency reloads the page. It happens inside the app's own Playwright specs and dev server config, so the fix belongs in the app's generated Vite config (see the change proposal in the PR), not in the Factory.
- `npm install` per sandbox: left out; it sits in the restore window gate.

## Why

A live build took 27 minutes; about 12.5 of them were page tests that were bound to fail (p2p baseline 383 s, two stash checks of about 122 s) and one red baseline test hid every possible regression.
