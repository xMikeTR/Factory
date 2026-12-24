module Factory.Core.Tests.UiRoutesTests

open Factory.Core
open Factory.Core.Tests.Support

// A neutral screen: "Quick add" stages a write and fills in nothing; "Open form" > fill "Name" > "Add" stages one that has a field.
let private spec =
    """{"screen":"tickets","component":"TicketList","states":{"loading":{"pending":["tickets"],"initial":true},"ready":{},"form":{},"staging":{"unsaved":true},"saving":{"pending":["tickets"]},"failed":{"failed":["tickets"],"unsaved":true,"error":"Save failed."},"error":{"failed":["tickets"],"error":"Could not load."}},"data":{"tickets":{"source":"GET /api/tickets","sample":[]}}}"""

let private step f e on t : UiPathStep = { From = f; Event = e; On = on; To = t }
let private ev name = $"""{{"event":"{name}"}}"""
let private click name = $"""{{"click":{{"role":"button","name":"{name}"}}}}"""
let private fill name = $"""{{"fill":{{"role":"textbox","name":"{name}"}}}}"""

let private load = step "loading" "DATA_ARRIVES" (ev "DATA_ARRIVES") "ready"
let private quick = step "ready" "CLICK_QUICK_ADD" (click "Quick add") "staging"
let private open' = step "ready" "CLICK_OPEN_FORM" (click "Open form") "form"
let private typed = step "form" "FILL_NAME" (fill "Name") "form"
let private add = step "form" "CLICK_ADD" (click "Add") "staging"
let private save = step "staging" "CLICK_SAVE" (click "Save") "saving"
let private fails = step "saving" "SAVE_FAILS" (ev "SAVE_FAILS") "failed"

// The shortest way to every state goes through "Quick add", as designc's paths do.
let private bothPaths : UiPath list =
    [ { Target = "ready"; Steps = [ load ] }
      { Target = "staging"; Steps = [ load; quick ] }
      { Target = "failed"; Steps = [ load; quick; save; fails ] }
      { Target = "form"; Steps = [ load; open' ] }
      { Target = "staging"; Steps = [ load; open'; typed; add ] }
      { Target = "failed"; Steps = [ load; open'; typed; add; save; fails ] } ]

let private quickOnly : UiPath list = bothPaths |> List.take 3

let private scenarioText =
    """test("TK-1 example 1", async () => {
    await page.getByRole("button", { name: "Open form" }).click();
    await page.getByRole("textbox", { name: "Name" }).fill("A");
    await page.getByRole("button", { name: "Add" }).click();
    await page.getByRole("button", { name: "Save" }).click();
  });
"""

let private scenarioScreen text : ScenarioScreen =
    { Screen = "tickets"; Component = "TicketList"; Test = { Path = "ui-contract/tests/tickets.scenarios.page.test.tsx"; Sha256 = ""; Text = text }
      Scenarios = [ { Id = "TK-1"; Operation = Some("addTicket", "POST", "/tickets"); Examples = [ 1, "one" ] } ] }

let private ctxWith text = UiRoutes.ctxOf spec [ scenarioScreen text ] [ "tickets" ]
let private ctx = ctxWith scenarioText

let private contains (needle: string) (text: string) = text.Contains needle
let private failedLine (t: string) = t.Split('\n') |> Array.find (fun l -> l.Contains "test(\"failed aria\"")

let tests : (string * (unit -> unit)) list =
    [ "ui routes: the page test reaches failed through the route that has data, not the first one found", fun () ->
          let old = UiPageTest.textFor "tickets" "TicketList" "src/TicketList.tsx" [ "ready"; "failed" ] spec bothPaths
          let now = UiPageTest.textForWith ctx "tickets" "TicketList" "src/TicketList.tsx" [ "ready"; "failed" ] spec bothPaths
          check (contains "Quick add" (failedLine old)) "main drives the data-less Quick add"
          check (not (contains "Quick add" (failedLine now))) "the change does not"
          check (contains "Open form" (failedLine now) && contains "\"fill\"" (failedLine now) && contains "\"name\":\"Add\"" (failedLine now)) "it fills the form, then Add"
          check (contains "\"name\":\"Save\"" (failedLine now)) "and still saves"
      "ui routes: every path that commits a write walks a route with data; titles and transitions are kept", fun () ->
          let t = UiOverlayPathTest.textWithRoutes ctx [] "tickets" "TicketList" "src/TicketList.tsx" """{"initial":"loading"}""" bothPaths
          let lines = t.Split('\n') |> Array.filter (fun l -> l.StartsWith "  { target:")
          equal 6 lines.Length "one literal per path"
          check (lines |> Array.forall (fun l -> not (contains "CLICK_SAVE" l) || contains "Open form" l)) "a path that saves goes through the form"
          check (contains "path 3: loading > ready > staging > saving > failed" t) "the title is the path's own"
      "ui routes: a path through a data-less control with no other route stops before the write and says so", fun () ->
          let steps = UiRoutes.pathSteps ctx quickOnly quickOnly[2]
          equal [ "CLICK_QUICK_ADD" ] (steps |> List.skip 1 |> List.map (fun s -> s.Event)) "stops after staging"
          let f = UiRoutes.findings ctx quickOnly |> List.exactlyOne
          equal None f.Alternative "no other route"
          equal [ "failed" ] f.Faults "the state that needs it"
          equal "Quick add" f.Name "the control"
      "ui routes: the finding names the route that works when there is one", fun () ->
          let f = UiRoutes.findings ctx bothPaths |> List.exactlyOne
          equal (Some "button 'Add'") f.Alternative "alternative"
          equal [ 3; ] f.Paths "path numbers"
      "ui routes: a one-click write that a scenario declares is left as it is", fun () ->
          let one : UiPath list = [ { Target = "failed"; Steps = [ load; step "ready" "CLICK_ARCHIVE" (click "Archive all") "saving"; fails ] } ]
          let text = """test("TK-2 example 1", async () => {
    await page.getByRole("button", { name: "Archive all" }).click();
  });
"""
          let c = ctxWith text
          equal one (UiRoutes.routed c one) "paths unchanged"
          equal [] (UiRoutes.findings c one) "nothing to say"
          let t = UiPageTest.textForWith c "tickets" "TicketList" "src/TicketList.tsx" [ "failed" ] spec one
          check (contains "Archive all" t) "driven through the one click"
      "ui routes: a staging control the approved scenario clicks is supplied by it", fun () ->
          let text = """test("TK-3 example 1", async () => {
    await page.getByRole("button", { name: "Quick add" }).click();
  });
"""
          equal [] (UiRoutes.findings (ctxWith text) quickOnly) "Quick add is proven"
      "ui routes: a handover with no scenarios is generated exactly as before", fun () ->
          let none = UiRoutes.ctxOf spec [] [ "tickets" ]
          equal false none.Writes "no write declared"
          let a = UiPageTest.textFor "tickets" "TicketList" "src/TicketList.tsx" [ "ready"; "failed" ] spec bothPaths
          equal a (UiPageTest.textForWith none "tickets" "TicketList" "src/TicketList.tsx" [ "ready"; "failed" ] spec bothPaths) "page test"
          let p = UiOverlayPathTest.textWith [] "tickets" "TicketList" "src/TicketList.tsx" """{"initial":"loading"}""" bothPaths
          equal p (UiOverlayPathTest.textWithRoutes none [] "tickets" "TicketList" "src/TicketList.tsx" """{"initial":"loading"}""" bothPaths) "path test"
          equal [] (UiRoutes.findings none bothPaths) "no findings"
      "ui routes: a scenario that declares only reads changes nothing", fun () ->
          let readOnly = { scenarioScreen scenarioText with Scenarios = [ { Id = "TK-1"; Operation = Some("list", "GET", "/tickets"); Examples = [] } ] }
          equal false (UiRoutes.ctxOf spec [ readOnly ] [ "tickets" ]).Writes "reads are not writes"
      "ui routes: a scenario with no operation (it only checks what the screen shows) is not a write", fun () ->
          let shows = { scenarioScreen scenarioText with Scenarios = [ { Id = "TK-2"; Operation = None; Examples = [ 1, "one" ] } ] }
          equal false (UiRoutes.ctxOf spec [ shows ] [ "tickets" ]).Writes "no operation, no write"
      "ui routes: a select the scenario makes and the machine does not model is added before the staging click", fun () ->
          let text = """test("TK-4 example 1", async () => {
    await page.getByRole("button", { name: "Open form" }).click();
    await page.getByRole("textbox", { name: "Name" }).fill("A");
    await page.getByRole("combobox", { name: "Kind" }).selectOptions("x");
    await page.getByRole("button", { name: "Add" }).click();
  });
"""
          let steps = UiRoutes.pathSteps (ctxWith text) bothPaths bothPaths[2]
          check (steps |> List.exists (fun s -> s.On.Contains "\"select\"" && s.On.Contains "Kind")) "the select is there"
          let at = steps |> List.findIndex (fun s -> s.On.Contains "Kind")
          equal "Add" (match steps[at + 1].On with o when o.Contains "Add" -> "Add" | o -> o) "and comes before Add" ]
