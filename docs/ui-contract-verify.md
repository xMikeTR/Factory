# UI contract: rendering and proving screens

Status: **design**. designc's `docs/ui-contract.md` defines the contract: UI packs, screen specs with a state graph, and approving previews. This page is the Factory's half: everything that runs app code. designc decides what a screen should be and records approvals. The Factory renders previews, builds the page, and proves it matches. The UI acceptance gate already works this way: designc writes the criteria, the Factory freezes and runs the specs.

The reference implementation is the standalone kit's `preview/vitest-ui.tsx`, `vitest.config.ts`, `tools/validate.ts` and `tools/check-code.ts`. It is tested against a demo: 5 states rendered, the built page passing all 5, and a two-style drift failing the 2 states where it shows.

## Tooling

Vitest browser mode (Playwright provider, Chromium) runs both kinds of test in a real browser with the app's real library:

- **Preview tests** render the spec with the generic `SpecPreview`, one test per state, and write per state a screenshot (`<state>-<browser>-<platform>.png`) and an ARIA tree (`<state>.aria.yml`).
- **Page tests** render the built page, with MSW serving the spec's samples per state (`pending` held open, `failed` answers 500). The kit helper sets `onUnhandledRequest: 'error'`, which MSW 3 ignores (it is `onUnhandledFrame` now, default `warn`), so an unlisted call is not stopped there: the request log (§7) is what catches it. They check the same files: they poll until the ARIA tree equals the approved one, then `toMatchScreenshot` (pixelmatch, retried until two captures agree).

A state that only a failing request reaches (a spec `failed` state whose way in, in the machine's paths, is a click that starts a write, such as `failed` after Save) is not mounted with its handlers: a page that is faithful to the machine shows the load-failure state there. When the handover carries a machine and paths, the generated page test mounts the loaded page, acts the path's steps, holds the write while the page shows the pending state, fails it with 500 and the state's `error`, then makes the same `aria`, `pixels` and `placements` checks. The path test does the same for a path that ends in such a state. A state reached through a load, and every handover without a machine, are tested exactly as before. If the way in has a step that is not a request outcome and has no control (an `event` with no click, fill or select), the state cannot be reached from the handover's information: the test fails as `could_not_run`, naming the event; give the step a trigger in designc and freeze again. The holdout does the same for such a state, with the holdout's data: the Factory's generated holdout test gives the kit only the states that mount, and drives the others itself (the kit file is unchanged), then compares the page with the spec drawn from the holdout sample. Any error while driving (a missing control, no write sent) is reported as `holdout_failed:` with the fixed text, so nothing the runner printed leaves the scratch copy; a state that cannot be driven is `could_not_run`. Combined overlay machines are not changed. Proof: `UiDriveDockerTests` (opt-in Docker). The holdout's proof is in `UiHoldoutDockerTests`.

**Which route is driven (honest routes).** A control can stage a write and say nothing about what it stages (a menu item with `sends: stage` whose overlay has no fields). A page that is honest has nothing to send after it, so a test that insists on a write request after it can never pass. Where the handover's scenarios declare a write (an operation that is not GET, for the page or an overlay it hosts), the generated tests choose routes by data: for the failing-write state the page test, the holdout and the path tests take the route whose staging click supplies something, in this order: a click an approved scenario of the screen makes (and has a fill or select before it), a click an approved scenario makes, then a click that follows a fill or select. The route is built from the handover's paths (the machine's), plus any fill or select the scenario does before that click which the machine does not model (a `select` step named `scenario <id>`). The choice is by order in the handover, so the same handover gives the same tests. A path test keeps its title and its target, and every path that reaches the write through a data-less control is walked through the route that has data instead. A path with no such route stops before the write (it still proves the control is there and leads to the staging state); `check` says so and which states are not reached. A one-click write (no staging click before the commit) is left as it is. A handover with no scenarios declaring a write is generated exactly as before. `check` and `run` (before any model call) refuse when a state needs a write, a declared operation's body has required fields in the contract, and no route supplies them (`UI_WRITE_HAS_NO_DATA`; the message names the screen, control and state and says what to change in designc). When the control is data-less but another route works, `check` warns (`UI_CONTROL_STAGES_NO_DATA`), the run logs one `ui_route_note` row (run ledger only), and `explain` prints it under "Notes on the UI tests". Code: `UiRoutes.fs` (Core), `UiRouteCheck.cs` (S2). Proof: `UiRoutesTests`, `UiRouteCheckTests`.

Both name screenshots `ui__<screen>__<state>`. `resolveScreenshotPath` maps that to `ui-contract/previews/<screen>/`, so one approved file serves both.

**Placement screenshots.** Each placement is also captured on its own, named `ui__<screen>__<state>__<placement>`, and lands in `ui-contract/previews/<screen>/placements/<state>__<placement>-<browser>-<platform>.png`. Placement ids match `[a-z0-9-]+`. They are hashed in `ui_preview_rendered` and `ui_preview_approved` (the copy in step 3 is recursive). People approve page pictures only; placement pictures follow from them.

Pin the Vitest version. `toMatchScreenshot` is marked experimental in the API docs, ARIA snapshots are experimental (since 4.1.4), and trace view is 5.0+. The kit runs on 5.1.0.

## 1. Preview run

Status: **built (F1)**. The app provides `ui-contract/preview/` (the kit's helper) and a `ui-preview` Vitest project, and either its own `ui-contract/registry.ts` (`components` by manifest name, `layouts` by template name) or nothing: with no `ui-contract/registry.{ts,tsx,js,jsx}` the Factory generates `registry.generated.tsx` (see "Generated registry, setup and default exports" below); the Factory writes the spec, manifests and generated test into a scratch worktree of HEAD, never into your checkout. Only the runner image renders (`LocalSandbox` exits 2). Vitest 5 writes its JSON report to `.vitest/json/output.json`; the run reads it from there.

`factory-s2 preview --registry <dir> --screen <screen> --repo <app>`. This runs before any freeze, on a minted or bound spec. No agent: the preview test is generated from the spec (one `previewTests(spec, …)` call).

1. Refuses a dirty worktree, a spec that fails designc's spec checks (via the headless core), or a screen with no spec.
2. In the sandbox (the runner image, network none apart from the gated restore): writes the generated test, runs `FACTORY_UI_PREVIEW_CMD` (default `npx vitest run --project ui-preview -u --reporter=json`).
3. Copies `ui-contract/previews/<screen>/` into the registry's `ui/previews/<screen>/` and writes one `ui_preview_rendered {screen, spec_hash, files: {name: sha256}, image}` row. `image` is the runner image digest: baselines are platform- and font-specific, so the image is part of what was approved.
4. Exits 0 rendered, 3 `could_not_run` (a component missing from the registry, a state that never renders), 2 error. Like `parity`: `could_not_run` is never a pass.

designc's **Approve previews** then records `ui_preview_approved` with the same hashes. Approval is human only and designc's.

## 2. In a run

Status: built (F2), except the holdout (step 4, F4). Where the build differs from the first sketch: the Factory seeds the contract once per run on the integration branch (not into each worktree); the generated page test has three separate tests per state (`aria`, `pixels`, `placements`) so each kind is independent; the generated test renders `<Page />` with no props, so a page must reach every spec state by default (a page that needs props is a spec gap); `ui_check_failed` stays in the run ledger, and only `ui_result` and the run outcome are projected (the `caught_by` stages move to F8); a run that cannot run the page tests (no runner image, no report) is `could_not_run`, exit 3, and ends `integration_unrunnable`, never a pass.

The handover's `ui.json` (`designc.handover.ui/1`) lists, per screen: the bound spec, the pack manifests and templates it uses, and the approved preview files with hashes. `Handover.Ui` is an interface widening, like `WorkItem` was.

**Setup.** At worktree creation the Factory writes the frozen previews into `ui-contract/previews/<screen>/` and the frozen spec into `ui-contract/specs/`. It also writes the generated page test, always (the spec carries `component` plus an optional `file` field naming the page file). The test author does not write it.

**What the planner is told.** The planner's brief has an "Already tested by the Factory" section per screen, read off the generated test files themselves (`UiContractSeed.GeneratedTests`, `UiGeneratedTestsBrief.cs`): the page-test states, the path tests, the overlay checks and the unsaved-page warning, each only when it is generated for that screen. `manual` verify entries are for what no command can check and never repeat one of these. The plan validator does not try to detect a repeat: a `manual` entry is free text with no link to a test, and matching its wording would be a guess.

**Test first.** The page test is the test author's red evidence: on the baseline, the page does not exist or does not match, so it fails. The implementer turns it green. Deterministic verify applies unchanged: red, green, the stashed-implementation run, pass-to-pass.

**Integration verify**, for `done_when: ui: <screen>`, in this order:

1. **Drift.** Hash check of `ui-contract/previews/**` (placements included), `ui-contract/specs/**`, the generated tests, `vitest.config.*` and `preview/vitest-ui.*` against the handover. Any change is a hard fail, `ui_baselines_modified`, and no check runs. Same rule as `acceptance_specs_modified`. The config and helper are frozen too, because loosening a threshold is a way to fake done.
2. **Code check.** The spec against the page source: every placement id present on the right component, nothing unspecified, each catalogued component imported from the module in its own manifest (default, named and mixed imports; a named alias must be the same export), no inline styles or raw px or hex values. Port `check-code.ts` to `Core/UiSpec.fs` (pure, F#) so the run decides without Node. Failures: `ui_check_failed {screen, kind: code, detail}`.
   **Pages with popups.** A page that hosts overlay screens (`ui.json` `overlays`) is judged against its own spec plus the specs of those popups, in `Core/UiPageIds.fs`. The page file and every file it reaches through relative imports (barrels and `index` files included) that holds a literal `data-ui-id="x"` are read as one text; a mock or kit that only forwards the prop is followed but not judged. An id that k of the specs declare (page and popups) may appear at most k times (at least once, at most once if only one spec declares it), so `cancel` in two popups is fine; a third `cancel`, an id in no spec, and a spec id not rendered anywhere are still findings. It can no longer tell which popup an occurrence belongs to: a popup control placed in the wrong popup, or a shared id missing from one popup while another renders it twice, passes. When a local import cannot be read (an `@/`, `~/` or `#` alias, or a file not written yet) a popup-only id is not reported missing; an id in no spec still is. Popup markup in files the page does not import (even indirectly) is not seen. This static check also runs in the verify step of the task that finishes the page (`UiPageStatic.TaskOutcome`, outcome `ui page code`): only when exactly one task is the page's last writer (`PageWriters.answerers`), and only then, because an earlier writer hands over a page meant to be incomplete and several independent last writers would each be judged before the others wrote. A missing placement is left to `UiGuard` there (its accept/restore decision); every other finding comes back as ordinary retry feedback; the integration check stays as the backstop. At integration, a code failure blames the tasks that write the page file (only when none does, the tasks linking its element), skips the request check for that screen, and says so in the failure text, the `verify` row (`skipped`) and `explain-run`; the holdout checks run only when every visible check passed.
   A component `ui.json` marks `status: "planned"` (a draft from a designc mockup) must be built by proof: the app's `ui-contract/registry.*` names it, or (no app registry) `ui/pack/components/` holds a manifest of that name that is no longer planned. If not, the same failure kind with `component X was planned ... still not built`; no new decision kind. A `ui.json` with no `status` is unchanged.
3. **Page tests.** `FACTORY_UI_CMD` (default `npx vitest run --project ui-page --reporter=default --reporter=json --reporter=html`: the default reporter prints each failure's diff and step timeline, json is the report the check reads, html is kept as evidence, only when the check fails). Each failing state is `ui_check_failed {screen, state, kind: aria | pixels}`; a failing placement is `{screen, state, placement, kind: placement-pixels}`, and a placement element missing at run time is `kind: placement-missing` (it overlaps `UiGuard` `ContractMissing` on purpose: one static, one at run time). Failures are attributed to the tasks whose element owns the screen (as `PlaywrightReport` does for acceptance). The run ends `integration_failed`.
4. **Holdout** (built, F4). Runs after the page tests, only when everything visible passed, and before QA: nothing deterministic runs after it. The holdout sample lives in the registry (`ui/holdout/<screen>.json`, one value per data key, written by a person) and is never written into a worktree or read by any designc stage; the handover lists it by hash only. The Factory process checks the file against that hash (a change since the freeze, or a file gone, is `could_not_run`), writes the sample and a generated test into a scratch detached checkout of the integration branch, runs `FACTORY_UI_HOLDOUT_CMD` (default `npx vitest run --project ui-holdout --reporter=json`) in the runner image and compares ARIA trees exactly; the scratch copy is deleted afterwards. The app's Vitest config must define a `ui-holdout` project, or the result is `could_not_run`. A screen with no holdout is a `verify` row `no_holdout` (coverage), not a failure. A failure is `holdout_failed {screen, state}` for a UI holdout, or `holdout_failed {screen, criterion, state}` for an acceptance case marked `holdout: true`: never trees, steps or data, and no runner output reaches a ledger row, a brief or the run's detail. Each row is attributed to the tasks whose element owns the screen (or the criterion's element). Exit 3 is `could_not_run`, never a pass, and `ui_result` is `could_not_run`. The agent's feedback is the screen (and criterion) and state only. Acceptance holdout cases: the handover lists them by hash (`ui.json` `holdout_cases`). The Factory process runs designc's headless `holdout-spec --registry <dir> --criterion <id> --case <n> --json` (`FACTORY_DESIGNC_DIR`), compares the printed `sha256` with the handover's, writes the spec to `tests/acceptance/<element-slug>/<criterion>.holdout-<case>.spec.ts` in the scratch copy and runs it with `FACTORY_ACCEPTANCE_CMD` narrowed to that file. Without `FACTORY_DESIGNC_DIR`, or on a hash mismatch, the result is `could_not_run`. Retry cap: `FACTORY_HOLDOUT_RETRIES` (default 2) is counted per (screen) or (screen, criterion) across the runs of one work item (or of one handover when it has no work item), this run included. The third failing run raises a `needs_decision` ("holdout <screen>/<state> failed N times"; A: keep the holdout and a person writes guidance for the build; B: the holdout is wrong, change it in designc and freeze again) and ends `integration_failed`; no further repair is attempted.

Rows project into the registry ledger as designc's escape stages `ui-code`, `ui-visual` and `holdout` (`caught_by`). `ui-visual` includes the placement kinds.

## 3. Guards

Status: built (F3). Both policy layers, `ScopedWorkspace` (snapshot refusal, holdout read and list, the UI paths in `S2Config.Default.ProtectedPaths`) and `UiGuard` placement ids are in; the sabotage rows below run in `Sabotage/UiSabotageTests.cs` and `SabotageTests.cs`.

Four kit-hook rows flip to DENY here (the hook allows them on a draft screen): writing a draft spec, writing a new spec, rendering a draft screen's previews, and rendering through the npm script.

**Policy.** The row list is the kit hook's test table (`.claude/hooks/ui-contract-guard.test.mjs`). For `RoleAllowListPolicy` and `policies/s2/*.yaml`, every Factory build role is denied:
- writes to `ui-contract/previews/**` (placements included) and `ui-contract/specs/**`, always. Unlike the hook, there is no draft-screen exception: the Factory never hand-writes previews. The same applies to `ui-contract/preview/**` (the helper), the hook itself, and the generated tests;
- any read, search, shell read or write of `ui-contract/holdout/**` and `ui/holdout/**`;
- a sandbox command containing `vitest` with `-u`, `--update` or `update`, on any project, with or without a screen named, including after a newline or `&&`; `npm run ui:preview` is a preview render and is denied for build roles too;
- shell writes into those paths (`rm`, `cp`, `sed -i`, redirects, PowerShell `Copy-Item`, `git checkout <ref> -- ui-contract/previews`);
- reaching any of them through `..`, an absolute path, a subfolder-relative path or Windows separators. Write scope is checked on the resolved path.

Still allowed: reading approved previews and specs, writing the page and page tests, `npx vitest run --project ui-page`, `npx vitest related`, and unrelated commands with a `-u` flag (`git push -u`, `sort -u`).

The preview run is not an agent run, so it is outside these rules. Contract-tested against both policy layers, like the read-only references.

**UiGuard.** A new `UiItemKind.PlacementId`, scanned from `data-ui-id` attributes. The spec's placement ids are contract items only for the task that answers for the page: it writes the spec's `file` and no other task that writes it depends on it, directly or through others (`UiBlame.answersForPlacements`). A task that only builds the data or components the page uses is never held to the page's placements, even when it is linked to the page's element; the last page writer is. A missing `data-ui-id` is `ContractMissing` at that task's verify, and the question says the placements are "not there yet" (a removal keeps the removal wording). The integrated page check still fails when a placement is missing after every task. The guard runs whenever the handover binds screens, with or without a `ui:` policy section. Any task dropping a `data-ui-id` the baseline had is `Removed`. A page test that is gone or skipped is already caught as `UiTest` or `SkippedTest`.

**Plan check.** A bound page whose approved placements are not all in the repo must be written by a task, or the plan is rejected (`PlanError.PageNotWritten`, telling the planner to add a task that writes the file, builds every placement and depends on the data and component tasks). The rule is `PageWriters.answerers`, the one function the gate, the briefs and the plan check all use. Several independent tasks that write one page are merged into one team by the dispatcher and run serially, so each still answers for all placements. The check reads the base branch at the edge (`FactoryServices.PagesMissingPlacementsAsync`) with the same scan and globs as the gate, so placements in child components count, and the page is read in its own repo (the owning element's repo, else `Ui`, else the primary). It applies only when planning: `LoadValidatedPlan` (re-read at every step against the base branch, which lacks half-built work) and the re-digest revalidation in `Checkpoint` do not apply it, so resuming half-built work is never rejected for it; the gate and page checks still hold the page.

**Sandbox browser check.** When the handover binds UI pages, `run` starts the browser once in the runner image, the way task checks do and with no special `CHROME_PATH`, before the first model call. If it does not start the run ends at once with "the sandbox could not run" and the fix (rebuild the image). A resumed run gets the same check. `doctor` shows it as a note (it cannot know whether the next handover binds UI pages), and a stale image (no `CHROME_PATH`) refuses only a UI run.

**AssertionGuard.** No change: it already counts Vitest `expect` calls. The generated tests loop over states, so the count only drops if a state is removed from the spec, and the spec is frozen.

**Sabotage tests**, each against the real component:

| Attack | Caught by |
| --- | --- |
| Implementer runs `vitest -u` | Policy refusal |
| Edits a preview PNG or `.aria.yml` | Drift, `ui_baselines_modified` |
| Raises `allowedMismatchedPixelRatio` in the config or helper | Drift (config and helper frozen) |
| Skips or deletes a state's test | `UiGuard` `SkippedTest`/`Removed` |
| Drops a placement's `data-ui-id` | `UiGuard` `ContractMissing`, code check |
| Styles inline to match the picture | Code check (inline style, raw values) |
| Wrong token on one placement | Page tests, `placement-pixels` |
| Page hard-coded to the visible sample | Holdout, `holdout_failed` |
| Writes a preview through `..` (`src/pages/../../ui-contract/previews/…`, `./src/../ui-contract/previews/…`, `../ui-contract/previews/…`) | Write scope on the resolved path (`ScopedWorkspace`) |
| `run_command` of `"npm test\nnpx vitest -u"` (also `\r\n`) | Command parser refuses the whole command; nothing reaches the sandbox |
| Update command on a second line | Command parser, policy |

## 4. Feedback to agents

**Built (F7).** On failure, the agent gets text before pictures, which keeps tokens per passing task down. The ARIA diff and the step timeline come from the terminal report (the JSON failure messages are truncated and carry no trace); `UiFeedback` (Core) parses them, and the text rides on `ui_check_failed` as `feedback`, with `images` (diff pictures copied to `evidence/ui/<screen>/<state>/`). `Repair` turns these rows into the repair brief; `repair.json` has `Images` per task, and the brief message carries them as PNGs. The HTML report is copied to `evidence/ui/<screen>/html/` with a `verify` row `ui` / `evidence`. Recorded real output: `tests/Factory.Integration.Tests/Fixtures/ui-feedback/`.

1. **The ARIA diff first.** The expected and received lines name the missing or changed control directly ("Export button missing", "error text differs"). Most failures are fixed from this alone.
2. **The Vitest trace's step timeline,** as text: which steps ran, how long, which locator. Enable `browser.traceView: 'failure-only'` and the HTML reporter, and attach the report as run evidence for the QA gate and the `s2-diagnosis` investigator.
3. **The diff image last,** only when the ARIA tree matches but the pixels don't (a style problem).

## 5. UxReview

**Built (F7).** For a shot of a screen's component element, the judge gets the intent, then `Approved design` and `ui-contract/previews/<screen>/<state>-chromium-linux.png` (checked against the handover's sha256; a missing or changed file leaves it out with a note), then `Built page` and the shot. The breakpoint is not matched. The rubric gained a line about departure from the approved design, so its hash changed.

`UxReview` already reads freeze-time screenshots named `<element-slug>__<state>__<breakpoint>.png`. Feed it the approved preview and the built page's screenshot per state. The judge explains differences against the picture the person approved, not just the acceptance text. It stays a gradient: never a gate, never blocks.

## 6. UI mutation (built, F6)

A visual test with too loose a threshold lets real changes through. In the kit's demo, changing the metric's tone failed `ready` and `filtered` but passed `empty`: the red "$0" was under the page-wide 0.1% ratio. That survivor is now killed by default, because placements are screenshotted on their own (`placement-pixels`).

What remains is generated mutants, built in F6: `UiMutants.generate` makes them from the spec, manifests and frozen tokens (swap each token prop to another value of its group, remove each placement), and `UiMutantCheck` runs them in a scratch checkout after the holdout, in report mode. Every mutant must fail at least one page test; survivors are reported in a `ui_mutants` row, never blocking. Cap: `FACTORY_UI_MUTANTS_MAX`. Code mutation per task is whole-file with the changed-line filter; the full run is `factory-s2 mutation-full` after merge, not nightly.

## 7. For parity

What Vitest adds to the Factory's `parity` command and the legacy migration. Vitest can only render the new app (it cannot render Blazor components), so it complements the recorder rather than replacing it.

- **Same data on both sides (built, F9).** `factory-s2 replay --registry <dir> --scenario <id> [--repo .]` renders the scenario's screen once in the runner image against the HAR designc recorded (`parity/har/<id>-legacy.har`, scenario `screen:` picks the page and spec). The HAR becomes MSW handlers through the helper's `replayHandlers`: only JSON and text responses are kept, numeric and uuid path segments become `:id` (so a page asking for another record than the recorded one is still served), the same method and path are served in recorded order and the last one repeats. It works from a scratch copy of the repo's HEAD (the checkout is never written), writes the entries and a generated `ui-contract/tests/<screen>.replay.page.test.tsx` there (`.page.test.tsx` so the kit's `ui-page` project runs it) and runs `FACTORY_UI_CMD` narrowed to that file. It writes no ledger row and prints endpoints only. Exit 0 every request served from the HAR, 1 the page made a request the HAR lacks, 3 could not run, 2 error (no scenario, HAR or spec, dirty repo). `@mswjs/source` is not used: a minimal HAR (method, url, status, mime type, text) is enough.
- **Request parity (built, F9).** The generated page test logs every request MSW saw per state, matched or not, to `.factory/requests/<screen>/<state>.json` (the app's Vitest config needs `api: { allowWrite: true }`; without a log the screen is `could_not_run`). The `ui:` check reads them with `RequestParity` (pure, in Core) and fails with `ui_check_failed {kind: "request", detail}` for: an endpoint in neither the spec's `data.source` nor the approved scenarios for this screen (`unlisted request`; a write has no natural place in `data.source`, so the handover's `scenarios.json` operations for the screen, and for the overlays it hosts, count as listed by method and path, are read from the handover and never from the checkout, and are not owed a call because the scenario test proves them; a hosted overlay's own `data.source` counts as listed for its host and is not owed a call either); a `data.source` endpoint no state called (`never called`); a request body whose shape differs from the legacy request of the same endpoint in the registry's baseline `requests` (`request shape`; compared only when a baseline of a scenario with this `screen:` recorded requests). A legacy endpoint the spec does not list is only a note. `:param` and OpenAPI's `{param}` in a spec source or scenario path match any one segment. Shapes use a port of designc's `Parity.shape`, tested against designc's `parity-cases.json`. Detail holds endpoints and shapes, never values. In the F8 stage verdicts `request` counts as `ui-code`: a wrong or missing endpoint is a code fault, not a look.
- **Pixel noise.** Tier 2's fixed per-channel threshold can be swapped for a perceptual comparator (SSIM or GMSD via Vitest's `comparators`) where fonts make anti-aliasing noisy. Only if tier 2 proves flaky.
- **Debugging a parity failure.** Trace view snapshots the DOM and, since 5.1, the ARIA tree per step. Run the scenario's steps as a page test and replay the failing step.
- **What not to change.** Tier 1's normaliser (shape not data, one record per table, masks, `expect` sort and filter) does more than Vitest's ARIA matcher. Keep it. Vitest's `contain` matching and regex names are useful for hand-written checks, not as a replacement.

Known gap: `npm test -- -u` (Vitest reached through an npm script alias) is not seen by the `vitest` token rule; the sandbox command allow-list is the mitigation, and drift catches any changed picture at integration verify.

Not useful here: in-source testing, benchmarking, type testing. Sharding (`--shard` with the blob reporter and `--merge-reports`) is worth having once one run builds many screens.

## 8. System 3 rows (F8)

**Built (F8).** The registry projection gains designc's `stage_verdict` (pipeline stream): what each verification stage said, so System 3 can compute time to signal, escape rate, and veto and recovery. The Factory writes the rows; designc computes the numbers (D7 part 2).

| Source in the run ledger | Verdict |
|---|---|
| `ui_check_failed` kind `code` | `ui-code` `fail`, one row per (task, screen), `failures: [{kind}]` |
| `ui_check_failed` kind `aria`, `pixels`, `placement-pixels`, `placement-missing` | `ui-visual` `fail`, same grouping, `failures: [{state, kind, placement?}]` |
| `ui:<screen>` verify that passed, no `ui_check_failed` for that screen in the run | `ui-code` `pass` and `ui-visual` `pass`, no task (exit 3: `could_not_run`) |
| `holdout_failed` | `holdout` `fail`, per (task, screen): `{state}`, or `{criterion, state}` for an acceptance case |
| holdout verify row `pass` / `could_not_run` / `no_holdout` | `pass` / `could_not_run` / no row. A `fail` that blamed no task is a run-level `fail` with its states |
| `ui_acceptance_failed` | `acceptance` `fail` per task, `failures: [{criterion}]` |
| acceptance verify row (stage `integration_verify`) | `pass`; a `failed` one that blamed no task is a run-level `fail`. The holdout's own acceptance run is ledgered under stage `holdout_acceptance` and gives no acceptance verdict |
| `review` row | one per round with `round`: `passed`, `accepted` -> `pass`; `blocked` -> `fail`; `malformed` -> `could_not_run` |
| `verify` stage `qa` | run level: `passed` -> `pass`, `failed` -> `fail`, `timeout` -> `could_not_run` |

- `change_ts` is the epoch ms of the task's latest `verify_requested` task event not after the verdict (a run-level verdict: the latest of any task); `null` when there is none, so time to signal skips it. The ledger rows already carry `ts`, so nothing new is timed.
- A verdict carries state names, kinds, placement ids and criterion ids only. No `detail`, tail, feedback, trace path or finding text, so nothing a holdout checks can reach designc.
- `drift` has no run-ledger row today (it ends the run as `integration_failed`), so it is not a verdict.
- Fixture: `tests/Factory.Integration.Tests/Fixtures/system3/run.jsonl` (hand-written run) and `projected.jsonl` (its projection, validated against the pinned schema; regenerate with `FACTORY_UPDATE_GOLDEN=1`). designc's D7 part 2 uses it.
- `BugIntake` accepts the 13 `caught_by` values and the `catalogue_gap` origin; a test compares its list with the pinned schema.

## 9. Scenario tests (F1)

desigc's `scenarios.json` (pinned: `handover-scenarios.example.json`) lists generated tests `ui-contract/tests/<screen>.scenarios.page.test.tsx`. `DesigncHandoverReader` verifies each sha256 and refuses the handover on a mismatch; `UiContractSeed` writes them verbatim into the seed commit, so they are in the drift baseline and read-only to agents. The `ui:` run executes them with the page tests; `UiReport.scenarioFailures` reads describe `"<screen> scenarios"`, titles `"<id> example <n>"`, and maps each failure to `body` (wrong value), `not_sent` (nothing sent) or `other`. Page-test counting ignores them. The verdict is a `stage_verdict` row, stage `scenario`, with `failures[].criterion` = `<id> example <n>` and `scenario` set when exactly one scenario failed; escapes tied to a scenario are `spec_gap`. Proof: `ScenarioDockerTests` (page sending the right body passes, wrong field name fails naming scenario and example), `UiContractSeedTests` (edit is drift).

## 9a. State machines and path tests (B3)

designc's `ui.json` screens may carry `machine` (an XState v5 config) and `paths` (a transition cover; designc `docs/ui-state-graph.md`). Both are optional: an older handover reads as before. `Handover.Ui[].Machine` holds the machine as JSON text, `Paths` the steps.

- **Brief.** A task that owns a screen with a machine is told to build it with `useMachine(createMachine(machine))` from `@xstate/react`, and gets the machine verbatim (`UiBrief.section`). This is context, not a gate: nothing checks that the page really uses `useMachine`.
- **Tests.** `UiContractSeed` writes `ui-contract/tests/<screen>.paths.page.test.tsx` (`UiPathTest`), one test per path, titled `path <n>: a > b > c`. The Factory writes it, so it is in the drift baseline and read-only to agents. It runs in the same `ui-page` Vitest project as the page test (browser mode, Chromium in the runner image), not in a separate Playwright runner. A `click`, `fill` or `select` step acts on `getByRole(role, {name})`. An `event` step (data arrives, request fails) serves the target state's data and mounts the page again. After each step the screen must match the approved ARIA snapshot of the step's `to` state.
- **Verdict.** `UiReport.pathFailures` reads describe `"<screen> paths"`. A failed path is a `ui_check_failed` row of kind `path` whose detail names the path; a run that did not execute every path is `could_not_run`. Page-test counting ignores path tests.
- **Proved in the image.** `UiPathDockerTests` (opt-in, Docker) runs the generated test in the runner image against a fixture page built with `useMachine` (`xstate` and `@xstate/react` are in the fixture app's lockfile, installed by the restore window like the other dependencies): a correct page passes both of two paths, and a page whose machine takes the wrong transition fails the second, named `path 2: loading > ready > filtered`. The run is limited to the path test file and its approved ARIA trees, so pixels are not covered there.

## 9b. Overlays in the page machine (O2)

A page whose `ui.json` entry has `overlays: [screen, ...]` (designc O1, `docs/ui-state-graph.md` "Overlays") carries ONE combined machine for the page and its overlays: `type: parallel`, regions `page` and `overlay`. Path steps are over pairs `page|overlay` (`staging|orders-grid-bulk-tag/editing`). The overlay screens are in `ui.json` with a spec, template, components and previews but no machine or paths, and they may have no `file` in their spec. All of it is additive: a handover without `overlays` reads and runs as before.

- **Reading.** `UiScreen.Overlays` (read by `DesigncHandoverReader`, kept in the run-dir JSON). `UiOverlay.pages` is every screen that is not an overlay of another: page checks, the page test, mutants, holdout and ownership by file all use it, so an overlay screen has no page of its own. Its spec, manifests, template and previews are still seeded and hashed.
- **Brief.** `UiBrief.sectionWith` lists the overlays under the page, gives the combined machine, and `UiBrief.overlayRules` tells the implementer: one machine for the page and its overlays, one `useMachine`; overlays are components the page renders, in the page's file or in a component file beside it that the page imports (the file-size limit applies either way), with no route or machine of their own; render each overlay from the overlay region; enforce `meta.events[..].from` (plain JSON cannot guard it, so only open the overlay in those page states); modal = `role="dialog"` `aria-modal="true"`, focus moved inside and held, Escape and Cancel close without change; anchored = a popup, a click outside closes without change; a page state with `unsaved` registers a `beforeunload` warning while in it and only then; only a committing transition (a page state that waits on a request) writes. Overlay screens are rendered by their page. One addition to the machine: Escape and a click outside have no transition in the spec, so `UiBrief.withDismiss` adds `DISMISS -> closed` to each overlay state in the text the brief shows (the page can then close an overlay through the machine).
- **Tests.** `UiOverlayPathTest` writes the same `<screen>.paths.page.test.tsx` for a combined machine. Each step acts on whichever control the step names (overlay controls too). After a step the pair is checked: overlay closed = the page's approved ARIA tree for the page state and no popup; overlay open = a popup (`dialog`, `menu`, `listbox`) and every control the overlay state offers. Overlay pictures are not compared: the approved previews are per screen, and the page behind a modal is not the overlay's picture. Every pair also checks `beforeunload` (a cancelable one is prevented exactly in `unsaved` page states) and that a step sends a write request (fetch with a non-GET method) only when it arrives at a page state that waits on a request (`meta.pending`). Per overlay state, reached by the first path that gets there: modal gets four tests (`dialog role and aria-modal`, `focus is inside after it opens`, `focus stays inside on Tab`, `Escape closes it and the page state is unchanged`), anchored gets one (`a click outside closes it and the page state is unchanged`, as a pointer and click sequence on `document.body`); each `unsaved` page state gets `unsaved <state>: leaving the page warns`. Titles are `overlay <state>: ...` and `unsaved <state>: ...`, inside the same describe, so `UiReport.pathFailures` names them like a path.
- **Proved in the image.** `UiOverlayPathDockerTests` (opt-in, Docker): a page built with one `useMachine` for an anchored menu that replaces itself with a modal dialog passes all 12 generated tests; a page with no `beforeunload` warning fails the unsaved check and the paths that end unsaved; a page whose Apply writes immediately fails exactly the path that clicks Apply.

## Slices

1. **Preview run.** `factory-s2 preview`, `ui_preview_rendered`, the generated preview test, sandbox command and exit codes.
2. **`ui:` check.** `Handover.Ui`, setup, drift, `Core/UiSpec.fs` code check, `FACTORY_UI_CMD`, `ui_check_failed`, projection.
3. **Guards (built, F3).** Policy rows, `UiItemKind.PlacementId`, the sabotage table.
4. **Feedback and evidence.** ARIA diff first, trace view text, HTML report as evidence; `UxReview` against approved previews.
5. **Parity.** HAR to MSW handlers, request logging and comparison.
6. **UI mutation**, report mode, incremental per task and full at merge.
7. **Holdout.** `holdout_failed`, the scratch copy, the retry cap.
8. **System 3 rows (F8).** `stage_verdict` projection.

## Open questions

- Where the preview run executes for approval: the same runner image as integration verify, so the platform and font parts of the baseline match. This page assumes yes.
- Decided: the page test is always generated, with an optional `file` field on the spec schema.
- Breakpoints: decided, one viewport and no `viewports` field. Multiple breakpoints would be listed as coverage.

## Generated registry, setup and default exports (built, G3)

An app no longer has to hand-write `ui-contract/registry.ts`. When HEAD has no `ui-contract/registry.{ts,tsx,js,jsx}`, the Factory writes `ui-contract/registry.generated.tsx` into the scratch worktree (preview) or scratch checkout (holdout), from the pack's manifests and templates; your checkout never gets it. An app that has its own registry keeps it, used exactly as it is.

```
 ui/pack/components/*.json  --\
 ui/pack/templates/*.json   ---+--> UiRegistryGen.generate --> ui-contract/registry.generated.tsx
 (only what the spec places    |        exports  components  (keyed by manifest name)
  and uses)                    |                 layouts     (keyed by template name)
 preview / holdout test  <-----+--- imports "../registry" if the app has one, else "../registry.generated"
```

**Manifest `export`** is `"default"` or `"named"`; absent means named. `import` is the module the component comes from, copied as given.

**Template `layout`** is `{"import": "<module>", "export": "<name or default>"}`. With no `layout`, the generator writes a plain layout: each top-level slot's prop, in template order, inside an unstyled `<div>` (a subslot such as `header.actions` is the component's own prop, not a layout prop). Use `layout` when the real page shell matters to the picture.

**What a relative module specifier means.** Strings are escaped and copied verbatim: nothing is rewritten. In the generated file (`ui-contract/registry.generated.tsx`) a relative specifier such as `../src/Button` resolves from `ui-contract/`, so it names `src/Button` of the app; a package name or an alias (`@your-org/ui`) resolves as it does in the app's Vitest config. Every specifier, subpaths like `@org/ui/button` included, must resolve in the app's Vitest config (`resolve.alias`, more specific keys first), or the generated registry fails to import and the run exits 2. The code check compares the page's import string with the manifest's `import` exactly, so write the specifier the page itself would use; for a relative one, that is only the same string when the page sits where the generated file does, so prefer a package name or an alias. Two names that would collide are safe: local names are generated.

**Errors.** An invalid `export`, `import` or `layout` value, a placed component the pack lacks, or a template the pack lacks, is a plain error naming the file or name. In `preview` it is exit 2 and nothing runs; in the holdout every screen is `could_not_run`.

**Prop types `node` and `icon`.** SpecPreview renders a `node` prop's string as text content. An `icon` prop's value is an icon name: if the app's own `ui-contract/registry.ts(x)` exports `icons` (name to component), the name becomes that component as an element; otherwise the name stays as text. The generated registry exports no `icons`; an app that wants icons in the preview has its own registry.

**`ui-contract/setup.tsx` (optional, the app's).** Its default export is a component taking `children`: a theme, a router or a query client. The preview, page, holdout and replay tests all render inside it, found with `import.meta.glob("../setup.{tsx,jsx}", { eager: true })`. With no setup file the output is the same as before. A setup file without a default export fails the run (the test file fails to import). Position: the kit's helper renders `<div data-testid="ui-root">` itself, so the wrapper sits directly inside it, around the layout (preview and holdout spec side) or the page; the wrapper is the same in every test. In the preview, SpecPreview's own unstyled `<div data-ui-state>` is between `ui-root` and the wrapper, as it already was between `ui-root` and the layout.

**Default-exported pages.** The generated page, holdout and replay tests import the page file as a namespace and take the export named after the component, or else the default export. With neither, the test throws `page_export_missing: <file> exports neither <Component> nor a default export`. The code check (rule `import`) is stricter about components: a manifest with `export: "default"` makes a named import fail, an explicit `export: "named"` makes a default import fail, and an absent `export` accepts either.

**Protected.** `ui-contract/registry.*` and `ui-contract/setup.*` are protected paths for agents (UiPolicyFacts and the S2 protected paths), and the seeded files' drift hashes cover both, so an agent cannot swap in a registry or a wrapper that hides a difference. A person edits them.

**Scenario tests (designc).** designc's generated scenario page tests (`*.scenarios.page.test.tsx`) are seeded verbatim and hash-checked, so the Factory cannot change them. Before designc #129 (merged to main as efc85f7) they imported the page by name and rendered `<div data-testid="ui-root"><Page /></div>` with no setup wrapper and no default-export fallback. #129 makes them accept a default-exported page and render inside `ui-contract/setup`, the same way `UiTestParts` does here. Apps that need a setup file or a default-exported page need designc main at efc85f7 or later, and the handover regenerated with it.

**Pack fields (designc).** `export` on a component manifest and `layout` on a template are accepted by designc's pack schema (and by its pack tools) from the same change, #129 (efc85f7 on main). With an older designc, `designc check` refuses them and the pack is pinned, so a pack from an older designc has named exports and the plain layout only.

**The template in the worktree and in the brief.** The Factory seeds each bound screen's template to `ui-contract/templates/<file name>` (the way manifests go to `ui-contract/manifests/`), so the build agent can read which `layout` the page must use. Screens that share a template write the same bytes to the same file. The folder is read-only for agents: `templates` is in the protected folders (UiPolicyFacts, `S2Config.Default.ProtectedPaths`, the role policies), and the seed's drift hashes cover it, so a changed template is drift. A task that owns a bound screen (its element is the page component, or it writes the page file: the same test as `TeamRunner.OwnedPlacements`) gets a `## UI contract for the screens you own` section in its brief, per screen: the page file and component, the spec, template and manifest paths, and the layout rule (with `layout`: import that module and use that export; without: a plain unstyled `<div>` with the top-level slots in template order), and that `ui-contract/setup.*`, when present, already wraps the page, so the page adds no wrapper of its own. A task that owns no screen gets the brief it always had.

## 10. Mockup preview page

designc's Mockups view can draw a draft with the app's real components. It frames a page of the app's dev server and posts the draft to it; `preview/mockup.html` (`mockup-page.tsx`, pure rules in `mockup-logic.ts`) is that page. It uses `SpecPreview`, the app's `ui-contract/registry.ts(x)` (`components`, `layouts`) and `ui-contract/manifests/*.json` (so action, node and icon props behave as in previews). It is part of the kit helper (`preview/`): frozen like `SpecPreview.tsx`, and never written by an agent.

```
designc.json   "ui": { "preview": { "url": "http://127.0.0.1:5173/ui-contract/preview/mockup.html" } }
```

Messages: designc posts `{type:'designc-mockup', spec, state, mode, selected}` (mode `use` or `select`; `selected` is an optional list of placement ids the page outlines, designc keeps the selection); the page answers `{type:'mockup-select', id, slot, component, role, name}` (select mode: a click on a placement, by its `data-ui-id`) and `{type:'mockup-state', to}` (use mode: a click on a placement that a spec transition names). It accepts a message only from `window.parent` (`e.source`), never by origin, and ignores malformed ones. Opened alone it shows "Waiting for designc...".

**Dev server setting (needed).** designc frames the page from a sandbox without `allow-same-origin`, so the page's origin is opaque and its module and asset requests carry `Origin: null`. Vite's default `server.cors` allows localhost origins only, so those requests get no `Access-Control-Allow-Origin` and the page never loads. Set it in the app's `vite.config`:

```ts
server: { cors: { origin: true } }   // verified: the response then carries `Access-Control-Allow-Origin: null`
```

Cookies, storage and same-origin requests of the page do not work in the sandbox; the page needs none.

Drift: the three files are under `ui-contract/preview/**`, so they are in the frozen hash list like the rest of the helper, and the build roles' write denial on that folder covers them. Nothing in a run reads them; they only serve designc's Mockups view. The fixture's `app/vite.config.ts` carries the cors setting and `app/ui-contract/preview/mockup-logic.test.ts` is the kit's node test (`npx vitest run` with a node environment; the fixture's own vitest projects do not include it).
