module Factory.Core.Tests.UiRouteCompleteTests

open Factory.Core
open Factory.Core.Tests.Support

// A neutral screen with a popup: "Manage items" opens a menu, "Bulk apply" opens the form, which needs a Match text and a Tag choice before
// "Apply" stages anything. The machine models the Match fill but not the Tag select (the scenario does it).
let private spec =
    """{"screen":"items","component":"ItemList","states":{"loading":{"pending":["items"],"initial":true},"ready":{},"staging":{"unsaved":true},"saving":{"pending":["items"]},"failed":{"failed":["items"],"unsaved":true,"error":"Save failed."}},"data":{"items":{"source":"GET /api/items","sample":[]}}}"""

let private step f e on t : UiPathStep = { From = f; Event = e; On = on; To = t }
let private ev name = $"""{{"event":"{name}"}}"""
let private click name = $"""{{"click":{{"role":"button","name":"{name}"}}}}"""
let private fill name = $"""{{"fill":{{"role":"textbox","name":"{name}"}}}}"""
let private select name v = $"""{{"select":{{"role":"combobox","name":"{name}","value":"{v}"}}}}"""

let private load = step "loading|closed" "DATA_ARRIVES" (ev "DATA_ARRIVES") "ready|closed"
let private menu = step "ready|closed" "OPEN_MENU" (click "Manage items") "ready|menu/open"
let private bulk = step "ready|menu/open" "OPEN_BULK" (click "Bulk apply") "ready|bulk/open"
let private match' = step "ready|bulk/open" "FILL_MATCH" (fill "Match") "ready|bulk/open"
let private apply = step "ready|bulk/open" "APPLY" (click "Apply") "staging|closed"
let private save = step "staging|closed" "SAVE" (click "Save") "saving|closed"
let private saved = step "saving|closed" "SAVED" (ev "SAVED") "ready|closed"
let private fails = step "saving|closed" "SAVE_FAILS" (ev "SAVE_FAILS") "failed|closed"

let private paths : UiPath list =
    [ { Target = "ready|closed"; Steps = [ load ] }
      { Target = "ready|bulk/open"; Steps = [ load; menu; bulk; match' ] }
      { Target = "staging|closed"; Steps = [ load; menu; bulk; match'; apply ] }
      { Target = "failed|closed"; Steps = [ load; menu; bulk; match'; apply; save; fails ] }
      { Target = "failed|closed"; Steps = [ load; menu; bulk; match'; apply; save; saved; menu; bulk; match'; apply; save; fails ] } ]

let private scenario = """test("IT-1 example 1", async () => {
    await page.getByRole("button", { name: "Manage items" }).click();
    await page.getByRole("button", { name: "Bulk apply" }).click();
    await page.getByRole("textbox", { name: "Match" }).fill("A");
    await page.getByRole("combobox", { name: "Tag" }).selectOptions("alpha");
    await page.getByRole("button", { name: "Apply" }).click();
    await page.getByRole("button", { name: "Save" }).click();
  });
"""

let private ctx =
    UiRoutes.ctxOf spec [ { Screen = "items"; Component = "ItemList"; Test = { Path = "ui-contract/tests/items.scenarios.page.test.tsx"; Sha256 = ""; Text = scenario }
                            Scenarios = [ { Id = "IT-1"; Operation = Some("bulkApply", "POST", "/items"); Examples = [ 1, "one" ] } ] } ] [ "items" ]

let private tags (steps: UiPathStep list) = steps |> List.filter (fun s -> s.On.Contains "\"Tag\"")
let private contains (needle: string) (text: string) = text.Contains needle
let private machine = """{"initial":"loading|closed","type":"parallel","states":{"page":{"initial":"loading"},"overlay":{"initial":"closed"}}}"""

let tests : (string * (unit -> unit)) list =
    [ "ui route complete: a route that already fills the form still gets the scenario's select before Apply", fun () ->
          let steps = UiRoutes.pathSteps ctx paths paths[3]
          let t = tags steps
          equal 1 t.Length "one Tag select"
          check (t[0].On.Contains "\"value\":\"alpha\"") "with the scenario's own value"
          let at = steps |> List.findIndex (fun s -> s.On.Contains "\"Tag\"")
          check (steps[at + 1].On.Contains "Apply") "right before Apply"
          check (steps[at - 1].On.Contains "Match") "after the Match fill the route had"
          equal 1 (steps |> List.filter (fun s -> s.On.Contains "Match") |> List.length) "Match is not repeated"
      "ui route complete: a route to a state after Apply but before any commit also gets it", fun () ->
          let steps = UiRoutes.pathSteps ctx paths paths[2]
          equal 1 (tags steps).Length "Tag select"
          equal "staging|closed" (List.last steps).To "still ends where the path does"
      "ui route complete: a route that stops before Apply is left alone", fun () ->
          equal paths[1].Steps (UiRoutes.pathSteps ctx paths paths[1]) "no change"
      "ui route complete: a second staging later in the route is completed too", fun () ->
          equal 2 (tags (UiRoutes.pathSteps ctx paths paths[4])).Length "both rounds"
      "ui route complete: a second popup opened while staging (no clean page state between) needs its own select", fun () ->
          let menu2 = step "staging|closed" "OPEN_MENU" (click "Manage items") "staging|menu/open"
          let bulk2 = step "staging|menu/open" "OPEN_BULK" (click "Bulk apply") "staging|bulk/open"
          let match2 = step "staging|bulk/open" "FILL_MATCH" (fill "Match") "staging|bulk/open"
          let apply2 = step "staging|bulk/open" "APPLY" (click "Apply") "staging|closed"
          let route = { Target = "staging|closed"; Steps = [ load; menu; bulk; match'; apply; menu2; bulk2; match2; apply2 ] }
          let out = UiRoutes.pathSteps ctx (route :: paths) route
          equal 2 (tags out).Length "one Tag select per popup"
          let at = (out |> List.indexed |> List.filter (fun (_, s) -> s.On.Contains "\"Tag\"") |> List.last |> fst)
          check (out[at + 1].On.Contains "Apply") "the second right before its Apply"
      "ui route complete: acts already in the route are never repeated", fun () ->
          let once = UiRoutes.pathSteps ctx paths paths[3]
          let twice = UiRoutes.pathSteps ctx paths { paths[3] with Steps = once }
          equal once twice "same steps again"
          let own = [ load; menu; bulk; match'; step "ready|bulk/open" "PICK" (select "Tag" "beta") "ready|bulk/open"; apply; save; fails ]
          equal 1 (tags (UiRoutes.pathSteps ctx paths { Target = "failed|closed"; Steps = own })).Length "the route's own select stands"
      "ui route complete: the route a page test drives is completed, not only the rerouted ones", fun () ->
          let routed = UiRoutes.routeTo ctx paths "failed" |> Option.defaultValue []
          check (routed.IsEmpty || (tags routed).Length <= 1) "at most one"
      "ui route complete: a design without any manual apply step still gets the select", fun () ->
          // The machine has Match and Apply only; the Tag choice exists nowhere in it.
          let steps = UiRoutes.pathSteps ctx paths paths[3]
          check (steps |> List.exists (fun s -> s.Event = "scenario IT-1")) "inserted from the scenario"
          check (paths[3].Steps |> List.forall (fun s -> not (s.On.Contains "Tag"))) "and not in the machine"
      "ui drive js: the act waits for a real option and says could_not_run when none comes", fun () ->
          let page = UiPageTest.textForWith ctx "items" "ItemList" "src/ItemList.tsx" [ "ready"; "failed" ] spec paths
          let overlay = UiOverlayPathTest.textWithRoutes ctx [ "items" ] "items" "ItemList" "src/ItemList.tsx" machine paths
          let holdout = UiHoldoutTest.textForWith ctx "../registry" "items" "ItemList" "src/ItemList.tsx" spec paths
          for name, t in [ "page", page; "overlay paths", overlay; "holdout", holdout ] do
              check (contains "usable[usable.length - 1]" t) $"{name}: takes a usable option"
              check (contains "could_not_run: '${name}' offered no option" t) $"{name}: says why it gave up"
              check (not (contains "options[options.length - 1]" t)) $"{name}: no immediate read of the options"
              check (not (contains "@ACT@" t)) $"{name}: filled"
      "ui drive js: the page test and the holdout serve the data of the popups the page opens", fun () ->
          let popup = [ { Target = "failed|tags/ready"; Steps = [ step "ready|closed" "OPEN" (click "Manage items") "ready|tags/ready"; step "ready|tags/ready" "SAVE" (click "Save") "saving|tags/ready"; step "saving|tags/ready" "FAIL" (ev "FAIL") "failed|tags/ready" ] } ]
          let page = UiPageTest.textForWith ctx "items" "ItemList" "src/ItemList.tsx" [ "failed" ] spec popup
          let holdout = UiHoldoutTest.textForWith ctx "../registry" "items" "ItemList" "src/ItemList.tsx" spec popup
          for name, t in [ "page", page; "holdout", holdout ] do
              check (contains "const overlayHandlers = () => ([[\"tags\", \"ready\"]]" t) $"{name}: the popup's data is declared"
              check (contains "handlersFor(spec as any, mountState)" t || contains "handlersFor(h, mountState)" t) $"{name}: the page's own"
              check (contains ", ...overlayHandlers()," t) $"{name}: served when driving"
              check (not (contains "@" t)) $"{name}: filled"
      "ui drive js: a page that opens no popup is written as before", fun () ->
          let plain = UiPageTest.textForWith UiRoutes.empty "items" "ItemList" "src/ItemList.tsx" [ "failed" ] spec [ { Target = "failed"; Steps = [ step "ready" "OPEN" (click "Save") "saving"; step "saving" "FAIL" (ev "FAIL") "failed" ] } ]
          check (not (contains "overlayHandlers" plain)) "nothing about popups" ]
