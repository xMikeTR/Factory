module Factory.Core.Tests.UiSpecTests

open Factory.Core
open Factory.Core.Tests.Support

let private spec =
    """{"screen":"bordereaux","component":"BordereauxList","states":{"default":{},"empty":{},"error":{}},
        "slots":{"header":[{"id":"hdr","component":"PageHeader"}],"main":[{"id":"table","component":"DataTable"}]}}"""

let private manifests =
    [ """{"name":"PageHeader","import":"@your-org/ui"}"""
      """{"name":"DataTable","import":"@your-org/ui"}"""
      """{"name":"Banner","import":"@your-org/ui"}""" ]

let private good =
    """import { PageHeader, DataTable } from "@your-org/ui";
export function BordereauxList() {
  return <div><PageHeader data-ui-id="hdr" title="Bordereaux" /><DataTable data-ui-id="table" density="compact" /></div>;
}"""

let private spec2 = """{"screen":"s","component":"P","slots":{"main":[{"id":"b","component":"Button"},{"id":"t","component":"DataTable"}]}}"""
let private twoMods = [ """{"name":"Button","import":"@/ui/kit"}"""; """{"name":"DataTable","import":"@re/frontend-shared"}""" ]
let private good2 =
    """import { Button } from "@/ui/kit";
import { DataTable } from "@re/frontend-shared";
export function P() { return <div><Button data-ui-id="b" /><DataTable data-ui-id="t" /></div>; }"""
let private rulesWith ms code = UiCodeCheck.check spec2 ms code |> List.map (fun p -> p.Rule)

let private writeSpec =
    """{"screen":"tickets","component":"TicketList","states":{"loading":{"pending":["tickets"]},"ready":{},"saving":{"pending":["tickets"]},"failed":{"failed":["tickets"],"error":"Save failed."},"error":{"failed":["tickets"],"error":"Could not load."}},"data":{"tickets":{"source":"GET /api/tickets","sample":[]}}}"""

let private step f e on t : UiPathStep = { From = f; Event = e; On = on; To = t }
let private ev name = $"""{{"event":"{name}"}}"""
let private click name = $"""{{"click":{{"role":"button","name":"{name}"}}}}"""
let private writePaths : UiPath list =
    [ { Target = "error"; Steps = [ step "loading" "REQUEST_FAILS" (ev "REQUEST_FAILS") "error" ] }
      { Target = "failed"
        Steps = [ step "loading" "DATA_ARRIVES" (ev "DATA_ARRIVES") "ready"
                  step "ready" "CLICK_SAVE" (click "Save") "saving"
                  step "saving" "SAVE_FAILS" (ev "SAVE_FAILS") "failed" ] } ]
let private stagedPaths : UiPath list =
    [ { Target = "failed"
        Steps = [ step "loading" "DATA_ARRIVES" (ev "DATA_ARRIVES") "ready"
                  step "ready" "STAGE" (ev "STAGE") "staging"
                  step "staging" "CLICK_SAVE" (click "Save") "saving"
                  step "saving" "SAVE_FAILS" (ev "SAVE_FAILS") "failed" ] } ]

let private rules code = UiCodeCheck.check spec manifests code |> List.map (fun p -> p.Rule)
let private baseline = Map [ "ui-contract/previews/b/default.png", "aa"; "ui-contract/specs/b.json", "bb" ]

let private report =
    """{"testResults":[{"assertionResults":[
        {"title":"default aria","status":"passed","failureMessages":[]},
        {"title":"empty pixels","status":"failed","failureMessages":["Error: screenshot differs ui__bordereaux__empty"]},
        {"title":"empty placements","status":"failed","failureMessages":["Error: Expected ui__bordereaux__empty__premium-actual-chromium-linux.png to match"]},
        {"title":"error placements","status":"failed","failureMessages":["Error: Placement 'hdr' has no element with data-ui-id=\"hdr\" in state 'error'. x"]},
        {"title":"error aria","status":"failed","failureMessages":["AssertionError: tree differs"]}]}]}"""

let private el id name = { Id = ElementId id; Name = name; CodeAreas = []; Risk = Low; InScope = true; Repo = None; Why = None; Gaps = []; Kind = None }
let private tk id elements writes =
    { Id = TaskId id; Title = ""; Instructions = ""; Elements = elements |> List.map ElementId; Writes = writes |> List.map PathPattern.createOrFail
      TestWrites = []; DependsOn = []; Covers = []; Verify = []; Unit = None }

let tests : (string * (unit -> unit)) list =
    [ "ui blame: the task that writes the component's file, else the tasks that link its element", fun () ->
          let els = [ el "E1" "BordereauxList"; el "E2" "Other" ]
          let ts = [ tk "T-1" [ "E1" ] []; tk "T-2" [ "E2" ] [ "src/BordereauxList.tsx" ]; tk "T-3" [ "E2" ] [ "src/other/**" ] ]
          let element, blamed = UiBlame.tasks els ts "BordereauxList" "src/BordereauxList.tsx"
          equal (Some "E1") element "element"
          equal [ TaskId "T-2" ] blamed "only the task that writes the file"
          equal [] (snd (UiBlame.tasks els ts "Nobody" "src/none.tsx")) "none"
      "ui blame: a task answers for placements only when it writes the page and no later page writer depends on it", fun () ->
          let page = "src/OrdersGrid.tsx"
          let dep (t: PlannedTask) ds = { t with DependsOn = ds |> List.map TaskId }
          let data = tk "T-1" [ "E1" ] [ "src/data/**" ]
          let comps = tk "T-2" [ "E1" ] [ "src/components/**" ]
          let last = dep (tk "T-3" [ "E1" ] [ page ]) [ "T-1"; "T-2" ]
          let plan = [ data; comps; last ]
          let answers t = UiBlame.answersForPlacements plan t page
          equal false (answers data) "data task does not write the page"
          equal false (answers comps) "components task does not write the page"
          equal true (answers last) "the page writer answers"
          // two page writers in turn: only the last (T-5 depends on T-4 through T-6)
          let first = tk "T-4" [ "E1" ] [ page ]
          let mid = dep (tk "T-6" [ "E1" ] [ "src/x/**" ]) [ "T-4" ]
          let final = dep (tk "T-5" [ "E1" ] [ page ]) [ "T-6" ]
          let plan2 = [ first; mid; final ]
          equal false (UiBlame.answersForPlacements plan2 first page) "earlier page writer"
          equal true (UiBlame.answersForPlacements plan2 final page) "later page writer"
          // independent page writers (no dependency) both answer; a lone task answers; a cycle does not hang
          equal true (UiBlame.answersForPlacements [ first; tk "T-7" [] [ page ] ] first page) "independent"
          equal true (UiBlame.answersForPlacements [ first ] first page) "alone"
          let a = dep (tk "A" [] [ page ]) [ "B" ]
          let b = dep (tk "B" [] [ page ]) [ "A" ]
          equal false (UiBlame.answersForPlacements [ a; b ] a page) "cycle terminates"
      "ui report: a failure under another screen's describe is not this screen's", fun () ->
          let r = """{"testResults":[{"assertionResults":[
              {"title":"empty pixels","ancestorTitles":["other page"],"status":"failed","failureMessages":["x"]},
              {"title":"empty pixels","ancestorTitles":["bordereaux page"],"status":"passed","failureMessages":[]}]}]}"""
          equal [] (UiReport.failures "bordereaux" r) "none"
          equal 1 (UiReport.executed "bordereaux" r) "executed"
      "integration: a could_not_run ui check is the environment's, a failed one is the code's", fun () ->
          let o code tail = { Name = "ui:b"; ExitCode = code; DurationMs = 1L; OutputTail = tail }
          check (IntegrationRun.classify [ o 3 "could_not_run: page pixels need the runner image" ] = IntegrationReading.Unrunnable [ "ui:b" ]) "unrunnable"
          check (IntegrationRun.classify [ o 1 "placement-pixels in empty" ] = IntegrationReading.CodeFailures) "code"
      "ui code check: the kit's good page passes", fun () -> equal [] (rules good) "no problems"
      "ui code check: a dropped data-ui-id is placement-missing", fun () ->
          equal [ "placement-missing" ] (rules (good.Replace("data-ui-id=\"hdr\" ", ""))) "rule"
      "ui code check: a placement on the wrong component", fun () ->
          equal [ "placement-component" ] (rules (good.Replace("<DataTable data-ui-id=\"table\"", "<PageHeader data-ui-id=\"table\"").Replace("DataTable }", "DataTable }"))) "rule"
      "ui code check: duplicate and unspecified ids", fun () ->
          let r = rules (good.Replace("data-ui-id=\"table\"", "data-ui-id=\"hdr\""))
          check (List.contains "duplicate-id" r && List.contains "placement-missing" r) "dup + missing"
          check (List.contains "unspecified-id" (rules (good.Replace("</div>", "<PageHeader data-ui-id=\"x\" /></div>")))) "unspecified"
      "ui code check: inline style fails", fun () ->
          check (List.contains "inline-style" (rules (good.Replace("<div>", "<div style={{ color: \"red\" }}>")))) "inline-style"
      "ui code check: raw hex and px fail", fun () ->
          check (List.contains "raw-value" (rules (good.Replace("\"compact\"", "\"#ff0000\"")))) "hex"
          check (List.contains "raw-value" (rules (good.Replace("\"compact\"", "\"12px\"")))) "px"
      "ui code check: raw elements and foreign imports fail", fun () ->
          check (List.contains "raw-element" (rules (good.Replace("<div>", "<div><button>x</button>")))) "raw-element"
          check (List.contains "import" (rules (good.Replace("\"@your-org/ui\"", "\"other-lib\"")))) "import"
          check (List.contains "uncatalogued" (rules (good.Replace("{ PageHeader, DataTable }", "{ PageHeader, DataTable, Toast }").Replace("<div>", "<div><Toast />")))) "uncatalogued"
      "ui code check: default import from the wrong module fails, the right one passes", fun () ->
          check (List.contains "import" (rulesWith twoMods (good2.Replace("import { Button } from \"@/ui/kit\";", "import Button from \"./evil\";")))) "default wrong"
          equal [] (rulesWith twoMods (good2.Replace("import { Button } from \"@/ui/kit\";", "import Button from \"@/ui/kit\";"))) "default right"
      "ui code check: mixed import reads the default too", fun () ->
          check (List.contains "import" (rulesWith twoMods (good2.Replace("import { Button } from \"@/ui/kit\";", "import Foo, { Button } from \"./evil\";")))) "mixed wrong"
          equal [] (rulesWith twoMods (good2.Replace("import { Button } from \"@/ui/kit\";", "import Foo, { Button } from \"@/ui/kit\";"))) "mixed right"
      "ui code check: a component must come from its own manifest's module", fun () ->
          let r = UiCodeCheck.check spec2 twoMods (good2.Replace("import { Button } from \"@/ui/kit\";", "import { Button } from \"@re/frontend-shared\";"))
          check (r |> List.exists (fun p -> p.Rule = "import" && p.Detail.Contains "@/ui/kit" && not (p.Detail.Contains "expected @re/frontend-shared"))) "names its own module only"
      "ui code check: an aliased export is not the component", fun () ->
          let r = UiCodeCheck.check spec2 twoMods (good2.Replace("import { Button }", "import { Foo as Button }"))
          check (r |> List.exists (fun p -> p.Rule = "import" && p.Detail.Contains "'Foo'")) "names the export"
      "ui code check: multi-line and type imports", fun () ->
          equal [] (rulesWith twoMods (good2.Replace("import { Button } from \"@/ui/kit\";", "import {\n  Button,\n  type ButtonProps,\n} from \"@/ui/kit\";"))) "multi-line right"
          equal [] (rulesWith twoMods (good2.Replace("import { Button } from", "import type { Foo } from \"./evil\";\nimport { Button } from"))) "type-only ignored"
          check (List.contains "import" (rulesWith twoMods (good2.Replace("import { Button } from \"@/ui/kit\";", "import {\n  Button,\n} from \"./evil\";")))) "multi-line wrong"
      "ui code check: a default import from a catalogue module is uncatalogued", fun () ->
          check (List.contains "uncatalogued" (rules (good.Replace("import {", "import Toast from \"@your-org/ui\";\nimport {").Replace("<div>", "<div><Toast />")))) "default uncatalogued"
      "ui baseline: untouched is no drift", fun () -> equal [] (UiBaseline.drift baseline baseline) "none"
      "ui baseline: modified, missing and added files drift", fun () ->
          let now = baseline |> Map.add "ui-contract/previews/b/default.png" "zz" |> Map.remove "ui-contract/specs/b.json" |> Map.add "ui-contract/previews/b/placements/x.png" "cc"
          let d = UiBaseline.drift baseline now
          equal 3 d.Length "three lines"
          check (d |> List.exists (fun l -> l.StartsWith "modified")) "modified"
          check (d |> List.exists (fun l -> l.StartsWith "missing")) "missing"
          check (d |> List.exists (fun l -> l.StartsWith "added")) "added"
      "ui baseline: an added file outside previews is not drift", fun () ->
          equal [] (UiBaseline.drift baseline (baseline |> Map.add "src/new.tsx" "q")) "ignored"
      "ui page test: literal test titles per state, no pageTests call", fun () ->
          let t = UiPageTest.text "bordereaux" "BordereauxList" "src/BordereauxList.tsx" [ "default"; "empty" ]
          check (t.Contains "import * as PageModule from \"../../src/BordereauxList\";") "import"
          for s in [ "default"; "empty" ] do
              for k in [ "aria"; "pixels"; "placements" ] do check (t.Contains $"test(\"{s} {k}\"") $"{s} {k}"
          check (not (t.Contains "pageTests(")) "no pageTests"
          check (t.Contains "await open(\"empty\")") "every test waits for the page root before it looks"
          check (not (t.Contains "error aria")) "only given states"
      "ui page test: logs every request MSW saw to .factory/requests/<screen>/<state>.json", fun () ->
          let t = UiPageTest.text "bordereaux" "BordereauxList" "src/BordereauxList.tsx" [ "default" ]
          for e in [ "request:match"; "request:unhandled"; "response:mocked" ] do check (t.Contains $"worker.events.on(\"{e}\"") e
          check (t.Contains "server.commands.writeFile(`.factory/requests/bordereaux/${current}.json`") "path"
          check (t.Contains "import { page, server } from \"vitest/browser\"") "server import"
      "ui report: failures map to kinds, states and placements", fun () ->
          let fs = UiReport.failures "bordereaux" report
          equal 4 fs.Length "four failures"
          let kind st k = fs |> List.find (fun f -> f.State = st && f.Kind = k)
          equal None (kind "empty" "pixels").Placement "pixels no placement"
          equal (Some "premium") (kind "empty" "placement-pixels").Placement "placement"
          equal (Some "hdr") (kind "error" "placement-missing").Placement "missing placement"
          check (fs |> List.exists (fun f -> f.State = "error" && f.Kind = "aria")) "aria"
      "ui report: scenario tests are read from the '<screen> scenarios' describe and never count as page tests", fun () ->
          let t (title: string) (st: string) (msg: string) =
              $"""{{"title":"{title}","ancestorTitles":["orders scenarios"],"status":"{st}","failureMessages":[{msg}]}}"""
          let body = "\"AssertionError: ORD-1-ts-01 example 1: POST /orders/tags body: expected { match: 'A-', tagg: 'Priority' } to deeply equal { match: 'A-', tag: 'Priority' }\""
          let none = "\"AssertionError: ORD-1-ts-01 example 2: POST /orders/tags body: expected undefined to deeply equal { match: 'B-200', tag: 'Hold' }\""
          let timeout = "\"Error: locator.click: Timeout 30000ms exceeded waiting for getByRole('button', { name: 'Tag orders' })\""
          let shows = "\"AssertionError: ORD-3-ts-01 example 1: shows: Table 'Bookings' shows 'Ann Lee R1': expected '' to contain 'Ann Lee R1'\""
          let rows =
              [ t "ORD-1-ts-01 example 1" "failed" body
                t "ORD-1-ts-01 example 2" "failed" none
                t "ORD-2-ts-01 example 1" "failed" timeout
                t "ORD-2-ts-01 example 2" "passed" ""
                t "ORD-3-ts-01 example 1" "failed" shows
                """{"title":"ready aria","ancestorTitles":["orders page"],"status":"passed","failureMessages":[]}""" ]
          let r = "{\"testResults\":[{\"assertionResults\":[" + System.String.Join(",", rows) + "]}]}"
          equal
              [ { ScenarioFailure.Criterion = "ORD-1-ts-01 example 1"; Kind = "body"; Detail = "" }
                { ScenarioFailure.Criterion = "ORD-1-ts-01 example 2"; Kind = "not_sent"; Detail = "" }
                { ScenarioFailure.Criterion = "ORD-2-ts-01 example 1"; Kind = "could_not_run"; Detail = "" }
                { ScenarioFailure.Criterion = "ORD-3-ts-01 example 1"; Kind = "shows"; Detail = "ORD-3-ts-01 example 1: the screen should have shown: Table 'Bookings' shows 'Ann Lee R1'" } ]
              (UiScenarioReport.failures "orders" r) "kinds"
          equal 5 (UiScenarioReport.executed "orders" r) "five ran"
          equal [] (UiReport.failures "orders" r) "page failures ignore them"
          equal 1 (UiReport.executed "orders" r) "page count ignores them"
          equal [] (UiScenarioReport.failures "other" r) "another screen's"
      "ui report: scenario tests pass, and a report with none says nothing ran", fun () ->
          let ok = """{"testResults":[{"assertionResults":[{"title":"ORD-1-ts-01 example 1","ancestorTitles":["orders scenarios"],"status":"passed","failureMessages":[]}]}]}"""
          equal [] (UiScenarioReport.failures "orders" ok) "none failed"
          equal 1 (UiScenarioReport.executed "orders" ok) "one ran"
          equal 0 (UiScenarioReport.executed "orders" """{"testResults":[]}""") "none ran"
      "ui holdout test: the kit's file for the screen, no props, the sample read from the scratch holdout folder", fun () ->
          let t = UiHoldoutTest.text "bordereaux" "BordereauxList" "src/BordereauxList.tsx"
          check (t.Contains "import * as PageModule from \"../../src/BordereauxList\";") "page import"
          check (t.Contains "import { components, layouts } from \"../registry\"") "registry import"
          check (t.Contains "../holdout/bordereaux.json") "holdout path"
          check (t.Contains "holdoutTests(spec as any, Page, { components, layouts: wrappedAll(layouts), manifests, holdout });") "no props"
          check (not (t.Contains "@")) "every placeholder filled"
      "ui holdout report: failed states, could_not_run, other failures and a missing report", fun () ->
          let st = [ "default"; "empty" ]
          let rep a b =
              $"""{{"testResults":[{{"assertionResults":[
                  {{"title":"default","ancestorTitles":["bordereaux holdout"],"status":"{fst a}","failureMessages":[{snd a}]}},
                  {{"title":"empty","ancestorTitles":["bordereaux holdout"],"status":"{fst b}","failureMessages":[{snd b}]}}]}}]}}"""
          let ok = ("passed", "")
          let hf = ("failed", "\"Error: holdout_failed: bordereaux/empty. Details are withheld.\"")
          let cn = ("failed", "\"Error: could_not_run: no holdout sample for 'bordereaux'.\"")
          let thrown = ("failed", "\"TypeError: Cannot read properties of undefined (reading 'Cedant Zed')\"")
          equal HoldoutHeld (UiHoldoutReport.read "bordereaux" st (rep ok ok)) "held"
          equal (HoldoutFailedStates [ "empty" ]) (UiHoldoutReport.read "bordereaux" st (rep ok hf)) "holdout_failed"
          equal (HoldoutFailedStates [ "default" ]) (UiHoldoutReport.read "bordereaux" st (rep thrown ok)) "the page threw on unseen data: a failure of that state"
          check (match UiHoldoutReport.read "bordereaux" st (rep cn cn) with HoldoutCouldNotRun _ -> true | _ -> false) "could_not_run"
          check (match UiHoldoutReport.read "bordereaux" st (rep ok ("skipped", "")) with HoldoutCouldNotRun _ -> true | _ -> false) "a skipped test never passes"
          check (match UiHoldoutReport.read "bordereaux" st "not json" with HoldoutCouldNotRun _ -> true | _ -> false) "no report"
          check (match UiHoldoutReport.read "bordereaux" st "{ broken" with HoldoutCouldNotRun _ -> true | _ -> false) "unreadable report"
          check (match UiHoldoutReport.read "bordereaux" st """{"testResults":[]}""" with HoldoutCouldNotRun _ -> true | _ -> false) "empty report"
      "ui holdout tail: generated text only, never the runner's words", fun () ->
          equal "holdout_failed: bordereaux/empty\nholdout_failed: bordereaux/error" (UiHoldoutReport.tail "bordereaux" (HoldoutFailedStates [ "empty"; "error" ])) "failed"
          check ((UiHoldoutReport.tail "b" (HoldoutCouldNotRun "x")).StartsWith "could_not_run:") "could not run"
          let leaky = """{"testResults":[{"assertionResults":[{"title":"default","status":"failed","failureMessages":["Error: could_not_run: Cedant Zed"]}]}]}"""
          check (not ((UiHoldoutReport.tail "b" (UiHoldoutReport.read "b" [ "default" ] leaky)).Contains "Zed")) "no runner text"
      "holdout cap: the third failure with the default cap of 2 escalates", fun () ->
          equal [ false; false; true ] ([ 1; 2; 3 ] |> List.map (HoldoutCap.exceeded 2)) "cap"
          check (HoldoutCap.exceeded 0 1) "cap 0"
      // ---- states only a failing write reaches (UiDrive) ----
      "ui drive: a failed state reached after a click into a pending state is driven; a load-failed state is mounted", fun () ->
          let t = UiPageTest.textFor "tickets" "TicketList" "src/TicketList.tsx" [ "loading"; "ready"; "saving"; "failed"; "error" ] writeSpec writePaths
          check (t.Contains "await drive(\"failed\", \"ready\", [{ on: {\"click\":{\"role\":\"button\",\"name\":\"Save\"}} }]);") "failed is driven from the loaded page"
          check (t.Contains "await open(\"error\")") "a load failure keeps the mount"
          check (t.Contains "await open(\"saving\")") "a pending state keeps the mount"
          check (t.Contains "test(\"failed aria\"" && t.Contains "test(\"failed pixels\"" && t.Contains "test(\"failed placements\"") "every assertion is still generated"
          check (t.Contains "checkAria(spec as any, \"failed\"" && t.Contains "checkPixels(spec as any, \"failed\")" && t.Contains "checkPlacements(spec as any, \"failed\")") "same checks"
          check (t.Contains "status: 500") "the write fails"
      "ui drive: a failed state behind an event with no control is could_not_run, never skipped", fun () ->
          let t = UiPageTest.textFor "tickets" "TicketList" "src/TicketList.tsx" [ "ready"; "failed" ] writeSpec stagedPaths
          check (t.Contains "could_not_run: state 'failed'") "named"
          check (t.Contains "event 'STAGE'") "which event"
          check (t.Contains "test(\"failed aria\"") "the test exists and fails"
      "ui drive: without a failing write the page and path tests are the old ones byte for byte", fun () ->
          let states = [ "loading"; "ready"; "error" ]
          equal (UiPageTest.text "tickets" "TicketList" "src/TicketList.tsx" states) (UiPageTest.textFor "tickets" "TicketList" "src/TicketList.tsx" states writeSpec writePaths) "page"
          let loadOnly = writePaths |> List.filter (fun p -> p.Target = "error")
          equal (UiPathTest.text "tickets" "TicketList" "src/TicketList.tsx" "loading" loadOnly) (UiPathTest.textFor "tickets" "TicketList" "src/TicketList.tsx" "loading" loadOnly writeSpec) "paths"
          equal (UiPageTest.text "tickets" "TicketList" "src/TicketList.tsx" [ "loading"; "failed" ]) (UiPageTest.textFor "tickets" "TicketList" "src/TicketList.tsx" [ "loading"; "failed" ] writeSpec []) "no paths"
      "ui holdout drive: a failing-write state is driven in the holdout with its own describe, the others stay with the kit", fun () ->
          let t = UiHoldoutTest.textFor "../registry" "tickets" "TicketList" "src/TicketList.tsx" writeSpec writePaths
          check (t.Contains "const drivenStates: string[] = [\"failed\"];") "only the failed state is taken from the kit"
          check (t.Contains "holdoutTests(mountable as any, Page,") "the kit gets the mountable states"
          check (t.Contains "\"failed\": { mountState: \"ready\", steps: [{ on: {\"click\":{\"role\":\"button\",\"name\":\"Save\"}} }] },") "the real steps"
          check (t.Contains "describe(`${spec.screen} holdout`") "the report's describe"
          check (t.Contains "holdout_failed: ${spec.screen}/${state}.") "the fixed failure text"
          check (t.Contains "status: 500") "the write fails"
          check (not (t.Contains "@")) "every placeholder filled"
          // The failure text is a template of the screen and state only: no catch variable, step or holdout value reaches it.
          check (t.Contains "catch { throw new Error(`holdout_failed:") "the caught error is dropped"
      "ui holdout drive: a state that cannot be driven is a could_not_run test, never skipped", fun () ->
          let t = UiHoldoutTest.textFor "../registry" "tickets" "TicketList" "src/TicketList.tsx" writeSpec stagedPaths
          check (t.Contains "{ cannot: \"could_not_run: state 'failed'") "named"
          check (t.Contains "if (\"cannot\" in how) throw new Error(how.cannot);") "a failing test"
      "ui holdout drive: without a failing write the holdout test is the old one byte for byte", fun () ->
          let plain = UiHoldoutTest.text "tickets" "TicketList" "src/TicketList.tsx"
          let loadOnly = writePaths |> List.filter (fun p -> p.Target = "error")
          equal plain (UiHoldoutTest.textFor "../registry" "tickets" "TicketList" "src/TicketList.tsx" writeSpec loadOnly) "load failures only"
          equal plain (UiHoldoutTest.textFor "../registry" "tickets" "TicketList" "src/TicketList.tsx" writeSpec []) "no paths"
      "ui drive: a combined page|overlay machine is read by its page part, so the failed state is still driven", fun () ->
          let combined =
              writePaths |> List.map (fun p ->
                  { p with Steps = p.Steps |> List.map (fun st -> { st with From = st.From + "|closed"; To = st.To + "|closed" }) })
          let t = UiPageTest.textFor "tickets" "TicketList" "src/TicketList.tsx" [ "loading"; "ready"; "saving"; "failed"; "error" ] writeSpec combined
          check (t.Contains "await drive(\"failed\", \"ready\", [{ on: {\"click\":{\"role\":\"button\",\"name\":\"Save\"}} }]);") "failed is driven from the loaded page"
      "ui drive: the path ending in the failed state walks the real steps", fun () ->
          let t = UiPathTest.textFor "tickets" "TicketList" "src/TicketList.tsx" "loading" writePaths writeSpec
          check (t.Contains "await walkFailing(paths[1].steps)") "driven"
          check (t.Contains "await walk(paths[0].steps)") "the load-failure path is as before"
]
