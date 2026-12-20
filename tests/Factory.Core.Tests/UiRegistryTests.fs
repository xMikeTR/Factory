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
                Components = []; Previews = []; Holdout = None; HoldoutCases = []; Planned = []; Machine = m; Paths = [] }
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
      "ui brief: no owned screen means no section, so such a task's brief is unchanged", fun () ->
          equal None (UiBrief.section []) "none"
      "ui brief: a screen names its files and the plain layout rule, and the setup rule", fun () ->
          let screen tpl : UiScreen =
              { Screen = "bordereaux"; Component = "BordereauxList"; File = "src/BordereauxList.tsx"
                Spec = { Path = "ui/specs/bordereaux.json"; Sha256 = ""; Text = "{}" }
                Template = { Path = "ui/pack/templates/list-detail.json"; Sha256 = ""; Text = tpl }
                Components = [ { Path = "ui/pack/components/Button.json"; Sha256 = ""; Text = "{}" } ]
                Previews = []; Holdout = None; HoldoutCases = []; Planned = []; Machine = None; Paths = [] }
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
