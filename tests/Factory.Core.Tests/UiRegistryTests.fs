module Factory.Core.Tests.UiRegistryTests

open Factory.Core
open Factory.Core.Tests.Support

let private button = """{"name":"Button","import":"@your-org/ui"}"""
let private table = """{"name":"DataTable","import":"@your-org/ui","export":"named"}"""
let private header = """{"name":"PageHeader","import":"@your-org/page-header","export":"default"}"""
let private plainTemplate = """{"name":"list-detail","slots":{"header":{"subslots":{"actions":{}}},"summary":{},"main":{},"aside":{}}}"""
let private layoutTemplate = """{"name":"form-wizard","slots":{"main":{}},"layout":{"import":"@your-org/layouts","export":"WizardLayout"}}"""
let private defaultLayout = """{"name":"detail","slots":{"main":{}},"layout":{"import":"@your-org/layouts/detail","export":"default"}}"""

let private ok r = match r with | Ok t -> t | Error es -> raise (AssertFailed("expected text, got: " + String.concat "; " es))
let private errors r = match r with | Error es -> es | Ok t -> raise (AssertFailed("expected errors, got: " + t))
let private has (needle: string) (t: string) msg = check (t.Contains needle) $"{msg}: missing {needle} in\n{t}"

/// A small combined page + overlay machine in the shape designc's `toXState(page, {overlays})` writes: an anchored menu `m` that replaces itself with a modal `b`.
let private combined = """{"id":"orders-grid","type":"parallel","meta":{"overlays":["m","b"]},"states":{
  "page":{"initial":"viewing","states":{
    "viewing":{"on":{"m/CLICK_STAGE":"staging"},"meta":{}},
    "staging":{"on":{"m/CLICK_STAGE":"staging","CLICK_SAVE":"saving"},"meta":{"unsaved":true}},
    "saving":{"on":{"SAVED":"viewing"},"meta":{"pending":["orders"]}}}},
  "overlay":{"initial":"closed","states":{
    "closed":{"on":{"CLICK_MANAGE":"m/open"}},
    "m/open":{"on":{"m/CLICK_STAGE":"closed","m/CLICK_BULK":"b/editing"},"meta":{"overlay":"m","state":"open","mode":"anchored","events":{
      "CLICK_STAGE":{"to":"closed","on":{"click":{"role":"button","name":"Stage"}},"sends":"stage","closes":true},
      "CLICK_BULK":{"to":"b/editing","on":{"click":{"role":"button","name":"Bulk"}}}}}},
    "b/editing":{"on":{"b/CLICK_APPLY":"closed"},"meta":{"overlay":"b","state":"editing","mode":"modal","events":{
      "CLICK_APPLY":{"to":"closed","on":{"click":{"role":"button","name":"Apply"}},"sends":"stage","closes":true},
      "CLICK_CANCEL":{"to":"closed","on":{"click":{"role":"button","name":"Cancel"}},"closes":true}}}}}}}}"""

let private combinedPaths : UiPath list =
    let step f e on t : UiPathStep = { From = f; Event = e; On = on; To = t }
    let manage = step "viewing|closed" "CLICK_MANAGE" """{"click":{"role":"button","name":"Manage"}}""" "viewing|m/open"
    [ { Steps = [ manage ]; Target = "viewing|m/open" }
      { Steps = [ manage; step "viewing|m/open" "m/CLICK_BULK" """{"click":{"role":"button","name":"Bulk"}}""" "viewing|b/editing" ]; Target = "viewing|b/editing" }
      { Steps = [ manage; step "viewing|m/open" "m/CLICK_STAGE" """{"click":{"role":"button","name":"Stage"}}""" "staging|closed" ]; Target = "staging|closed" } ]

let tests : (string * (unit -> unit)) list =
    [ "ui registry: named, default and absent export become the right import lines", fun () ->
          let t = ok (UiRegistryGen.generate [ button; table; header ] [ plainTemplate ])
          has "import { Button as __c_Button } from \"@your-org/ui\";" t "absent = named"
          has "import { DataTable as __c_DataTable } from \"@your-org/ui\";" t "named"
          has "import __c_PageHeader from \"@your-org/page-header\";" t "default"
          has "export const components = {" t "components"
          has "  \"Button\": __c_Button," t "keyed by manifest name"
          has "  \"list-detail\": __plain_0," t "keyed by template name"
      "ui registry: two components may share a module and a layout may share a component's name", fun () ->
          let shared = """{"name":"WizardLayout","import":"@your-org/layouts"}"""
          let t = ok (UiRegistryGen.generate [ button; """{"name":"Card","import":"@your-org/ui"}"""; shared ] [ layoutTemplate ])
          has "import { Button as __c_Button } from \"@your-org/ui\";" t "first"
          has "import { Card as __c_Card } from \"@your-org/ui\";" t "second, same module"
          has "import { WizardLayout as __c_WizardLayout } from \"@your-org/layouts\";" t "component"
          has "import { WizardLayout as __l_0 } from \"@your-org/layouts\";" t "layout with the component's name keeps its own local"
          has "\"form-wizard\": __l_0," t "layout key"
          check (not (t.Contains "import React")) "no plain layout, no React import"
      "ui registry: a default layout and a named one", fun () ->
          let t = ok (UiRegistryGen.generate [] [ defaultLayout; layoutTemplate ])
          has "import __l_0 from \"@your-org/layouts/detail\";" t "default"
          has "import { WizardLayout as __l_1 } from \"@your-org/layouts\";" t "named"
      "ui registry: a plain layout renders each top-level slot's prop in template order inside an unstyled div", fun () ->
          let t = ok (UiRegistryGen.generate [] [ plainTemplate ])
          has "import React from \"react\";" t "React for the JSX"
          has "const __plain_0 = (props: Record<string, React.ReactNode>) => <div>{props[\"header\"]}{props[\"summary\"]}{props[\"main\"]}{props[\"aside\"]}</div>;" t "slots in order, subslots left to their component"
          check (not (t.Contains "actions")) "a subslot is not a layout prop"
          check (not (t.Contains "style")) "unstyled"
      "ui registry: output is deterministic whatever the input order, and a repeated manifest is fine", fun () ->
          let a = ok (UiRegistryGen.generate [ table; button; button ] [ layoutTemplate; plainTemplate ])
          let b = ok (UiRegistryGen.generate [ button; table ] [ plainTemplate; layoutTemplate; plainTemplate ])
          equal a b "same text"
      "ui registry: module strings are escaped, so no manifest can inject code", fun () ->
          let evil = """{"name":"Button","import":"x\"; throw new Error(\"boom\"); //\n\u2028"}"""
          let t = ok (UiRegistryGen.generate [ evil ] [])
          has "from \"x\\\"; throw new Error(\\\"boom\\\"); //\\n\\u2028\";" t "escaped"
          equal 1 (t.Split('\n') |> Array.filter (fun l -> l.StartsWith "import ") |> Array.length) "one import line"
          equal "\"a\\\\b\\u2028\"" (UiRegistryGen.quote "a\\b\u2028") "backslash and separator"
      "ui registry: invalid fields are plain errors, not broken code", fun () ->
          let one m t = errors (UiRegistryGen.generate m t) |> String.concat "\n"
          has "`export` must be \"default\" or \"named\"" (one [ """{"name":"Button","import":"m","export":"both"}""" ] []) "export value"
          has "`export` must be \"default\" or \"named\"" (one [ """{"name":"Button","import":"m","export":5}""" ] []) "export type"
          has "`import` must be a non-empty module specifier" (one [ """{"name":"Button","import":""}""" ] []) "empty import"
          has "`import` must be a non-empty module specifier" (one [ """{"name":"Button"}""" ] []) "no import"
          has "valid identifier" (one [ """{"name":"Bad Name","import":"m"}""" ] []) "name"
          has "no `name`" (one [ """{"import":"m"}""" ] []) "no name"
          has "not valid JSON" (one [ "{" ] []) "json"
          has "needs both `import`" (one [] [ """{"name":"t","slots":{},"layout":{"import":"m"}}""" ]) "layout without export"
          has "needs both `import`" (one [] [ """{"name":"t","slots":{},"layout":{"export":"X"}}""" ]) "layout without import"
          has "is not \"default\" or a valid export name" (one [] [ """{"name":"t","slots":{},"layout":{"import":"m","export":"a-b"}}""" ]) "layout export"
          has "`layout` must be an object" (one [] [ """{"name":"t","slots":{},"layout":"m"}""" ]) "layout type"
          has "no `name`" (one [] [ """{"slots":{}}""" ]) "template name"
      "ui registry: every problem is reported together, and two different manifests with one name clash", fun () ->
          let es = errors (UiRegistryGen.generate [ """{"name":"A","import":""}"""; """{"name":"B","import":"m","export":"x"}""" ] [])
          equal 2 es.Length "both"
          let clash = errors (UiRegistryGen.generate [ button; """{"name":"Button","import":"other"}""" ] []) |> String.concat "\n"
          has "2 different manifests" clash "clash"
      "ui registry: forSpecs reads only what the spec places and uses, so a broken unused manifest cannot stop it", fun () ->
          let spec = """{"screen":"s","template":"list-detail","slots":{"header":[{"id":"h","component":"PageHeader"}],"main":[{"component":"DataTable"},{"id":"x","component":"DataTable"}]}}"""
          let broken = """{"name":"Unused","import":"","export":"nope"}"""
          let t = ok (UiRegistryGen.forSpecs [ spec ] [ button; table; header; broken; "{" ] [ plainTemplate; layoutTemplate; "{" ])
          has "__c_PageHeader" t "placed"
          has "__c_DataTable" t "placed"
          check (not (t.Contains "Button")) "not placed"
          check (not (t.Contains "form-wizard")) "template not used"
      "ui registry: a placed component or a used template the pack lacks is named", fun () ->
          let spec = """{"screen":"s","template":"nope","slots":{"main":[{"component":"Ghost"}]}}"""
          let es = errors (UiRegistryGen.forSpecs [ spec ] [ button ] [ plainTemplate ]) |> String.concat "\n"
          has "component 'Ghost' is used by the spec but the pack has none (ui/pack/components)" es "component"
          has "template 'nope' is used by the spec but the pack has none (ui/pack/templates)" es "template"
      "ui registry: several screens share one registry", fun () ->
          let s1 = """{"template":"list-detail","slots":{"main":[{"component":"Button"}]}}"""
          let s2 = """{"template":"form-wizard","slots":{"main":[{"component":"DataTable"}]}}"""
          let t = ok (UiRegistryGen.forSpecs [ s1; s2 ] [ button; table ] [ plainTemplate; layoutTemplate ])
          has "__c_Button" t "first"
          has "__c_DataTable" t "second"
          has "\"form-wizard\"" t "second template"
      "ui test parts: setup wraps only when the file exists, and a page may be named or default", fun () ->
          let t = UiTestParts.pageAndSetup "Claims" "src/pages/Claims.tsx"
          has "import.meta.glob(\"../setup.{tsx,jsx}\", { eager: true })" t "optional glob"
          has "(Setup ? (props: any) => <Setup><C {...props} /></Setup> : C)" t "no setup = the component itself"
          has "import * as PageModule from \"../../src/pages/Claims\";" t "namespace import without extension"
          has "pageExports[\"Claims\"] ?? pageExports[\"default\"]" t "named or default"
          has "page_export_missing: src/pages/Claims exports neither `Claims` nor a default export" t "clear error"
          has "setup_export_missing" t "a setup with no default export is an error"
          check (not (t.Contains "@")) "every placeholder filled"
      "ui page test: the page is imported by namespace and wrapped, in the page, holdout and replay tests alike", fun () ->
          let page = UiPageTest.text "bordereaux" "BordereauxList" "src/BordereauxList.tsx" [ "default" ]
          let hold = UiHoldoutTest.text "bordereaux" "BordereauxList" "src/BordereauxList.tsx"
          let replay = HarReplay.testText "bordereaux" "BordereauxList" "src/BordereauxList.tsx"
          for name, t in [ "page", page; "holdout", hold; "replay", replay ] do
              has "import * as PageModule from \"../../src/BordereauxList\";" t name
              has "const Page = wrapped(FoundPage);" t name
              has "import.meta.glob(\"../setup.{tsx,jsx}\"" t name
              check (not (t.Contains "@")) $"{name}: every placeholder filled"
          has "layouts: wrappedAll(layouts)" hold "holdout wraps the layouts too"
      "ui holdout test: the registry module is the app's or the generated one", fun () ->
          has "from \"../registry\";" (UiHoldoutTest.text "b" "B" "src/B.tsx") "default is the app's"
          has "from \"../registry.generated\";" (UiHoldoutTest.textFrom "../registry.generated" "b" "B" "src/B.tsx") "generated"
      "ui code check: a default-exported component imported by name fails, a named export imported as default fails only when stated", fun () ->
          let spec = """{"screen":"s","component":"P","slots":{"main":[{"id":"b","component":"Button"}]}}"""
          let code imp = $"{imp}\nexport function P() {{ return <div><Button data-ui-id=\"b\" /></div>; }}"
          let rules man imp = UiCodeCheck.check spec [ man ] (code imp) |> List.map (fun p -> p.Rule)
          let dflt = """{"name":"Button","import":"@ui/button","export":"default"}"""
          let named = """{"name":"Button","import":"@ui/button","export":"named"}"""
          let absent = """{"name":"Button","import":"@ui/button"}"""
          equal [] (rules dflt "import Button from \"@ui/button\";") "default ok"
          equal [ "import" ] (rules dflt "import { Button } from \"@ui/button\";") "default imported by name"
          equal [] (rules dflt "import { default as Button } from \"@ui/button\";") "`default as` is the default export"
          equal [] (rules named "import { Button } from \"@ui/button\";") "named ok"
          equal [ "import" ] (rules named "import Button from \"@ui/button\";") "named imported as default"
          equal [] (rules absent "import Button from \"@ui/button\";") "absent: default stays lenient"
          equal [] (rules absent "import { Button } from \"@ui/button\";") "absent: named ok"
          equal [] (rules dflt "import Button, { Other } from \"@ui/button\";") "mixed with the default"
      "ui baseline: a new registry or setup file is drift, a new source file is not", fun () ->
          let baseline = Map [ "ui-contract/specs/b.json", "bb" ]
          let d = UiBaseline.drift baseline (baseline |> Map.add "ui-contract/registry.ts" "x" |> Map.add "ui-contract/setup.tsx" "y" |> Map.add "src/x.tsx" "z")
          equal 2 d.Length "registry and setup"
          let changed = UiBaseline.drift (Map [ "ui-contract/setup.tsx", "a" ]) (Map [ "ui-contract/setup.tsx", "b" ])
          equal [ "modified: ui-contract/setup.tsx" ] changed "a changed setup"
      "ui brief: a screen with a machine is told to use useMachine with the machine verbatim; one without is not", fun () ->
          let machine = """{"id":"b","initial":"loading","states":{"loading":{"on":{"DATA_ARRIVES":"ready"}},"ready":{}}}"""
          let screen m : UiScreen =
              { Screen = "bordereaux"; Component = "BordereauxList"; File = "src/BordereauxList.tsx"
                Spec = { Path = "ui/specs/bordereaux.json"; Sha256 = ""; Text = "{}" }
                Template = { Path = "ui/pack/templates/list-detail.json"; Sha256 = ""; Text = "{}" }
                Components = []; Previews = []; Holdout = None; HoldoutCases = []; Planned = []; Machine = m; Paths = []; Overlays = []; ModalComponents = []; MachineFile = None; MachineInfo = None; Layout = None }
          let with' = (UiBrief.section [ screen (Some machine) ]).Value
          has "useMachine(createMachine(machine))" with' "useMachine"
          has machine with' "machine verbatim"
          let without = (UiBrief.section [ screen None ]).Value
          equal false (without.Contains "useMachine") "no machine, no instruction"
      "ui paths: one generated test per path, in order, each titled with its states", fun () ->
          let step f e on t : UiPathStep = { From = f; Event = e; On = on; To = t }
          let paths : UiPath list =
              [ { Steps = [ step "loading" "DATA_ARRIVES" """{"event":"data arrives"}""" "ready" ]; Target = "ready" }
                { Steps = [ step "loading" "DATA_ARRIVES" """{"event":"data arrives"}""" "ready"
                            step "ready" "CLICK_CLEAR" """{"click":{"role":"button","name":"Clear all"}}""" "ready" ]; Target = "ready" } ]
          let text = UiPathTest.text "bordereaux" "BordereauxList" "src/BordereauxList.tsx" "loading" paths
          has "describe(\"bordereaux paths\"" text "describe"
          has "const initial = \"loading\";" text "initial"
          has "test(\"path 1: loading > ready\", async () => { await walk(paths[0].steps); });" text "path 1"
          has "test(\"path 2: loading > ready > ready\", async () => { await walk(paths[1].steps); });" text "path 2"
          has """on: {"click":{"role":"button","name":"Clear all"}}""" text "the trigger as written"
          has "../../src/BordereauxList" text "page import"
          equal 2 (System.Text.RegularExpressions.Regex.Matches(text, "  test\\(").Count) "two tests"
      "ui paths: a failed path test is named by its title, and an unexecuted one is not counted", fun () ->
          let report =
              """{"testResults":[{"assertionResults":[
                {"title":"path 1: loading > ready","status":"passed","ancestorTitles":["bordereaux paths"],"failureMessages":[]},
                {"title":"path 2: loading > error","status":"failed","ancestorTitles":["bordereaux paths"],"failureMessages":["AssertionError: aria drift in error\n  at x"]},
                {"title":"ready aria","status":"failed","ancestorTitles":["bordereaux page"],"failureMessages":["nope"]}]}]}"""
          equal [ { Path = "path 2: loading > error"; Detail = "AssertionError: aria drift in error" } ] (UiReport.pathFailures "bordereaux" report) "named"
          equal 2 (UiReport.pathExecuted "bordereaux" report) "executed"
          equal 1 (UiReport.executed "bordereaux" report) "the page tests do not count path tests"
      "ui overlays: the brief gives the combined machine, the overlay rules, and leaves the overlay's file to the task", fun () ->
          let screen name overlays m : UiScreen =
              { Screen = name; Component = "OrdersGrid"; File = "src/OrdersGrid.tsx"
                Spec = { Path = $"ui/specs/{name}.json"; Sha256 = ""; Text = "{}" }
                Template = { Path = "ui/pack/templates/list-detail.json"; Sha256 = ""; Text = "{}" }
                Components = []; Previews = []; Holdout = None; HoldoutCases = []; Planned = []; Machine = m; Paths = []; Overlays = overlays; ModalComponents = []; MachineFile = None; MachineInfo = None; Layout = None }
          let page = screen "orders-grid" [ "orders-grid-tags-menu" ] (Some combined)
          let overlay = { screen "orders-grid-tags-menu" [] None with Component = "TagsMenu"; File = "" }
          let text = (UiBrief.sectionWith [ page; overlay ] [ page ]).Value
          has "ONE machine for the page and its overlays" text "one machine"
          has "single `useMachine(createMachine(machine))`" text "one useMachine"
          has "rendered" (text.Replace("Render each overlay from the `overlay` region", "rendered")) "overlay region"
          has "ONLY in those page states" text "from is enforced"
          has "`role=\"dialog\"` with `aria-modal=\"true\"`" text "modal"
          has "moves focus inside it when it opens and keeps focus inside" text "focus"
          has "closes on Escape and on Cancel, both without changing anything" text "escape"
          has "a click outside it closes it without changing anything" text "anchored"
          has "`beforeunload` handler while the page is in it" text "unsaved"
          has "Only a transition that commits" text "only commit writes"
          has "in the page's file or in a component file beside it that the page imports; the file-size limit applies to either" text "overlay location is left to the task"
          has "do not give them a route or a machine of their own" text "still not a page"
          has "Overlay `orders-grid-tags-menu` (component `TagsMenu`, rendered by the page `src/OrdersGrid.tsx`)" text "overlay line"
          has "\"type\": \"parallel\"" text "machine given"
          has "\"DISMISS\": \"closed\"" text "DISMISS added"
          // a page without overlays gets none of it
          let plain = (UiBrief.section [ screen "p" [] (Some """{"id":"b","initial":"a","states":{"a":{}}}""") ]).Value
          equal false (plain.Contains "overlay") "no overlay text for a page without overlays"
      "ui overlays: DISMISS is added to overlay states only, once, and anything else is returned as it was", fun () ->
          let once = UiBrief.withDismiss combined
          equal 2 (System.Text.RegularExpressions.Regex.Matches(once, "DISMISS").Count) "menu and dialog, not closed"
          equal once (UiBrief.withDismiss once) "idempotent"
          let plain = """{"id":"b","initial":"a","states":{"a":{}}}"""
          equal plain (UiBrief.withDismiss plain) "plain machine"
          equal "{" (UiBrief.withDismiss "{") "bad json"
      "ui overlays: the generated test walks pairs and adds a check per overlay state and per unsaved state", fun () ->
          let text = UiOverlayPathTest.textWith [ "b"; "m" ] "orders-grid" "OrdersGrid" "src/OrdersGrid.tsx" combined combinedPaths
          // a popup without a spec in the handover imports and serves nothing
          let bare = UiOverlayPathTest.text "orders-grid" "OrdersGrid" "src/OrdersGrid.tsx" combined combinedPaths
          check (not (bare.Contains "overlaySpec")) "no popup spec, no popup handlers"
          has "const initial = \"viewing|closed\";" text "initial pair"
          has "test(\"path 1: viewing|closed > viewing|m/open\"" text "path title with pairs"
          has "test(\"path 3: viewing|closed > viewing|m/open > staging|closed\"" text "path 3"
          has "\"m/open\": { mode: \"anchored\", controls: [{ role: \"button\", name: \"Stage\" }, { role: \"button\", name: \"Bulk\" }] }" text "anchored overlay"
          has "\"b/editing\": { mode: \"modal\", controls: [{ role: \"button\", name: \"Apply\" }" text "modal overlay"
          has "const unsavedStates: string[] = [\"staging\"];" text "unsaved states"
          has "const pendingStates: string[] = [\"saving\"];" text "pending states"
          has "anchoredChecks(\"m/open\", [{ from: \"viewing|closed\"" text "anchored check, steps to open it"
          has "modalChecks(\"b/editing\", [" text "modal check"
          has "unsavedCheck(\"staging\", [" text "unsaved check"
          has "dialog role and aria-modal" text "dialog check"
          has "focus is inside after it opens" text "focus check"
          has "Escape closes it and the page state is unchanged" text "escape check"
          has "a click outside closes it and the page state is unchanged" text "outside click"
          has "window.dispatchEvent(ev)" text "beforeunload dispatched"
          has "ev.defaultPrevented" text "defaultPrevented"
          has "a write request was sent by a step that does not commit" text "writes"
          has "../../src/OrdersGrid" text "page import"
          has "const holdWrites = () => worker.use(http.all(" text "a write is held until its outcome step"
          has "afterEach(() => { held?.(new HttpResponse(null, { status: 204 })); held = null; });" text "a write still held at the end of a test is answered"
          has "held!(outcome(to.page))" text "a request outcome answers the held write"
          has "could_not_run: step '${step.event}'" text "a control-less step that opens an overlay is could_not_run"
          // a popup reads its own data: its spec is imported and served after the page's handlers (the first to match wins)
          has "import overlaySpec0 from \"../specs/b.json\";\nimport overlaySpec1 from \"../specs/m.json\";" text "overlay specs imported"
          has "worker.use(...handlersFor(spec as any, state), ...handlersFor({ ...overlaySpec0, data: overlaySpec0.data ?? {} } as any, \"editing\"), ...handlersFor({ ...overlaySpec1, data: overlaySpec1.data ?? {} } as any, \"open\"));" text "overlay handlers come last"
          // one test per path, plus 4 modal + 1 anchored + 1 unsaved declared as helper calls
          equal 3 (System.Text.RegularExpressions.Regex.Matches(text, "\n  test\\(\"path ").Count) "three path tests"
          equal (Some "viewing|closed") (UiOverlayPathTest.initialOf combined) "initial"
          equal [ "staging" ] (UiOverlayPathTest.unsavedStates combined) "unsaved"
          check (UiOverlayPathTest.isCombined combined) "combined"
          check (not (UiOverlayPathTest.isCombined """{"id":"b","initial":"a","states":{"a":{}}}""")) "a plain machine is not"
      "ui overlays: a failed overlay check is named by its title like a path", fun () ->
          let report =
              """{"testResults":[{"assertionResults":[
                {"title":"overlay b/editing: focus is inside after it opens","status":"failed","ancestorTitles":["orders-grid paths"],"failureMessages":["AssertionError: expected false to be true"]},
                {"title":"path 1: a > b","status":"passed","ancestorTitles":["orders-grid paths"],"failureMessages":[]}]}]}"""
          equal [ { Path = "overlay b/editing: focus is inside after it opens"; Detail = "AssertionError: expected false to be true" } ] (UiReport.pathFailures "orders-grid" report) "named"
      "ui overlays: overlay screens are not pages", fun () ->
          let s name overlays : UiScreen =
              { Screen = name; Component = "C"; File = "f"; Spec = { Path = ""; Sha256 = ""; Text = "{}" }; Template = { Path = ""; Sha256 = ""; Text = "{}" }
                Components = []; Previews = []; Holdout = None; HoldoutCases = []; Planned = []; Machine = None; Paths = []; Overlays = overlays; ModalComponents = []; MachineFile = None; MachineInfo = None; Layout = None }
          let all = [ s "page" [ "ov" ]; s "ov" []; s "other" [] ]
          equal [ "page"; "other" ] (UiOverlay.pages all |> List.map (fun x -> x.Screen)) "pages"
      "ui brief: no owned screen means no section, so such a task's brief is unchanged", fun () ->
          equal None (UiBrief.section []) "none"
      "ui brief: a screen names its files and the plain layout rule, and the setup rule", fun () ->
          let screen tpl : UiScreen =
              { Screen = "bordereaux"; Component = "BordereauxList"; File = "src/BordereauxList.tsx"
                Spec = { Path = "ui/specs/bordereaux.json"; Sha256 = ""; Text = "{}" }
                Template = { Path = "ui/pack/templates/list-detail.json"; Sha256 = ""; Text = tpl }
                Components = [ { Path = "ui/pack/components/Button.json"; Sha256 = ""; Text = "{}" } ]
                Previews = []; Holdout = None; HoldoutCases = []; Planned = []; Machine = None; Paths = []; Overlays = []; ModalComponents = []; MachineFile = None; MachineInfo = None; Layout = None }
          let plain = (UiBrief.section [ screen plainTemplate ]).Value
          has "`src/BordereauxList.tsx`, component `BordereauxList`" plain "page"
          has "`ui-contract/specs/bordereaux.json`" plain "spec"
          has "`ui-contract/templates/list-detail.json`" plain "template"
          has "`ui-contract/manifests/Button.json`" plain "manifest"
          has "the template has no `layout`" plain "plain rule"
          has "template order inside a plain unstyled `<div>`" plain "order"
          has "do not add a theme, router or other wrapper" plain "setup rule"
          let real = (UiBrief.section [ screen layoutTemplate ]).Value
          has "imports `@your-org/layouts` and uses its export `WizardLayout`" real "named layout"
          check (not (real.Contains "no `layout`")) "not the plain rule"
          has "its default export" (UiBrief.section [ screen defaultLayout ]).Value "default layout"
          equal (Some("m", "X")) (UiBrief.layoutOf """{"layout":{"import":"m","export":"X"}}""") "layoutOf"
          equal None (UiBrief.layoutOf "{") "bad json"
      "ui policy facts: registry.* and setup.* in ui-contract are protected, other files there are not", fun () ->
          for p in [ "ui-contract/registry.ts"; "ui-contract/registry.tsx"; "ui-contract/setup.tsx"; "ui-contract/setup.jsx"; "ui-contract/registry.generated.tsx"
                     "src/../ui-contract/setup.tsx"; "/work/app/ui-contract/registry.js"; "ui-contract\\setup.tsx" ] do
              check (UiPolicyFacts.isUiProtected p) $"{p} is protected"
          check (not (UiPolicyFacts.isUiProtected "ui-contract/notes.md")) "other files"
          check (not (UiPolicyFacts.isUiProtected "src/registry.ts")) "src/registry.ts is the app's own code"
          check (not (UiPolicyFacts.isUiProtected "ui-contract/ui-tests/setup.tsx")) "nested"
          check (UiPolicyFacts.touchesUiContract "rm ui-contract/registry.ts") "shell removal"
          check (UiPolicyFacts.touchesUiContract "echo x > ui-contract/setup.tsx") "shell write" 
      "ui planned: a planned component is unbuilt until the app registry names it or a real manifest replaces the draft", fun () ->
          let draft = """{"name":"NewWidget","status":"planned"}"""
          let real = """{"name":"NewWidget","import":"@app/ui"}"""
          check (UiPlanned.unbuilt [ "NewWidget" ] None [ draft ] = [ "NewWidget" ]) "draft only"
          check (UiPlanned.unbuilt [ "NewWidget" ] None [] = [ "NewWidget" ]) "no manifest"
          check (UiPlanned.unbuilt [ "NewWidget" ] None [ real ] = []) "real manifest"
          check (UiPlanned.unbuilt [ "NewWidget" ] (Some "export const components = { NewWidget };") [] = []) "app registry names it"
          check (UiPlanned.unbuilt [ "NewWidget" ] (Some "export const components = { NewWidgetOld };") [] = [ "NewWidget" ]) "a longer name is not it"
          check (UiPlanned.unbuilt [] None [ draft ] = []) "nothing planned, nothing to check" ]
