# Overlays in the page machine (O2)

Date: 2026-12-21

Plan: `AgenticHarnessSystems/plans/ui-overlay-machine.md`, slice O2 (Factory). O1 is designc `aa947fe`; contracts re-pinned to it.

## What changed

- `UiScreen.Overlays` (Domain.fs, Json.fs, `DesigncHandoverReader`): read `overlays` of a `ui.json` screen. The combined machine stays opaque JSON; path steps keep their `from`/`to` strings, which for such a page are `page|overlay` pairs. A screen named in a page's `overlays` needs no `file` in its spec. Old handovers parse as before.
- `UiOverlay.pages`: new-style overlay screens are not pages. The page test, page check, mutants, holdout, ui result and ownership by file skip them; their spec, manifests, template and previews are still seeded.
- `UiBrief.sectionWith` / `overlayRules` / `withDismiss` (UiRegistry.fs): the brief for a page with overlays.
- `UiOverlayPathTest` (UiSpec.fs): generated `<screen>.paths.page.test.tsx` over pairs, plus per-overlay and unsaved checks and the no-write-unless-committing check. `UiContractSeed` chooses it when the machine is combined.
- Tests: `UiRegistryTests` (brief text, generated text, DISMISS), `UiMachineTests` (reader), `UiOverlayPathDockerTests` (Docker, 3 tests).
- Docs: `docs/ui-contract-verify.md` 9b.

## Decisions the plan left open

- Dismiss: Escape and a click outside have no transition in designc's machine, so the brief adds `DISMISS -> closed` to each overlay state in the text it shows. Only the brief's copy changes; the handover is untouched. A designc change that emits it would make this a no-op (it is added only when absent).
- Pair state assertion: overlay closed = the page's approved ARIA tree of the page state, plus no popup. Overlay open = a popup is there and each control the overlay state's `meta.events` names is. The overlay's own approved pictures are not compared against the page.
- Popup roles: modal must be `role=dialog|alertdialog` with `aria-modal="true"`; anchored may be `menu`, `listbox` or `dialog`.
- Outside click is simulated as pointerdown, mousedown, pointerup, mouseup and click events on `document.body`.
- Writes: a non-GET `fetch` during a step is allowed only when the step arrives at a page state with `meta.pending`; this is how "only a committing transition writes" is enforced in the path test. XHR is not seen.
- `beforeunload` is also asserted NOT prevented in a page state that is not `unsaved`.
- Paths for a real page are many (the tags fixture has 40); the generated test walks each from the start, as for any page.
