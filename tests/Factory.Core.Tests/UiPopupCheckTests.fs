module Factory.Core.Tests.UiPopupCheckTests

open Factory.Core
open Factory.Core.Tests.Support

// A page that hosts two popups (overlay screens). Each popup's spec is built inside the page, in its file or in files it imports.
// `cancel` is in both popups: the same id in two popups is fine.
let private page = """{"screen":"orders","component":"OrdersPage","slots":{"main":[{"id":"hdr","component":"PageHeader"},{"id":"add","component":"Button"}]}}"""
let private popupA = """{"screen":"orders-edit","component":"EditDialog","slots":{"main":[{"id":"name","component":"TextField"},{"id":"save","component":"Button"},{"id":"cancel","component":"Button"}]}}"""
let private popupB = """{"screen":"orders-remove","component":"RemoveDialog","slots":{"main":[{"id":"confirm","component":"Button"},{"id":"cancel","component":"Button"}]}}"""
let private manifests =
    [ """{"name":"PageHeader","import":"@acme/ui"}"""; """{"name":"Button","import":"@acme/ui"}"""; """{"name":"TextField","import":"@acme/ui"}""" ]

let private head = "import { PageHeader, Button, TextField } from \"@acme/ui\";\n"
let private pageBody = "export function OrdersPage() { return <div><PageHeader data-ui-id=\"hdr\" /><Button data-ui-id=\"add\" /></div>; }\n"
let private editBody = "function EditDialog() { return <div><TextField data-ui-id=\"name\" /><Button data-ui-id=\"save\" /><Button data-ui-id=\"cancel\" /></div>; }\n"
let private removeBody = "function RemoveDialog() { return <div><Button data-ui-id=\"confirm\" /><Button data-ui-id=\"cancel\" /></div>; }\n"

/// The check as the Factory runs it: no file reader for a single file.
let private rulesOf (code: string) =
    UiCodeCheck.checkPage page [ popupA; popupB ] false manifests code |> List.map (fun p -> p.Rule)

let private detailsOf (code: string) =
    UiCodeCheck.checkPage page [ popupA; popupB ] false manifests code |> List.map (fun p -> p.Detail)

/// A checkout in memory: repo-relative path -> text.
let private files (xs: (string * string) list) = let m = Map.ofList xs in fun (p: string) -> Map.tryFind p m

let private split (xs: (string * string) list) (pageCode: string) =
    let code, unresolved = UiPageIds.withPopupFiles (files xs) "src/OrdersPage.tsx" pageCode
    UiCodeCheck.checkPage page [ popupA; popupB ] unresolved manifests code |> List.map (fun p -> p.Rule)

let tests : (string * (unit -> unit)) list =
    [ "popup check: a page that follows the brief (popups built inside its file, `cancel` in two of them) has no findings", fun () ->
          equal [] (rulesOf (head + editBody + removeBody + pageBody)) "findings"
      "popup check: the same page judged only against its own spec reads every popup id as unspecified (the old behaviour)", fun () ->
          let old = UiCodeCheck.check page manifests (head + editBody + removeBody + pageBody) |> List.map (fun p -> p.Rule)
          check (List.contains "unspecified-id" old) "the old check cannot pass this page"
          check (List.contains "duplicate-id" old) "and calls the shared cancel a duplicate"
      "popup check: popups in files of their own, imported by the page, have no findings", fun () ->
          let pageCode = head + "import { EditDialog } from \"./EditDialog\";\nimport { RemoveDialog } from \"./popups/RemoveDialog\";\n" + pageBody
          let fs = [ "src/EditDialog.tsx", head + "export " + editBody; "src/popups/RemoveDialog.tsx", head + "export " + removeBody ]
          equal [] (split fs pageCode) "findings"
      "popup check: a popup file reached through a barrel (index) file is read too", fun () ->
          let pageCode = head + "import { EditDialog, RemoveDialog } from \"./popups\";\n" + pageBody
          let fs = [ "src/popups/index.ts", "export * from \"./EditDialog\";\nexport * from \"./RemoveDialog\";\n"
                     "src/popups/EditDialog.tsx", head + "export " + editBody; "src/popups/RemoveDialog.tsx", head + "export " + removeBody ]
          equal [] (split fs pageCode) "findings"
      "popup check: a file the page imports that carries no data-ui-id (a mock, a hook) is followed but never judged", fun () ->
          let pageCode = head + "import { useThing } from \"./useThing\";\n" + editBody + removeBody + pageBody
          equal [] (split [ "src/useThing.ts", "export const useThing = () => <button style={{ color: \"#fff\" }} />;" ] pageCode) "findings"
      "popup check: a helper that only forwards the data-ui-id prop (a mock kit) is followed but never judged", fun () ->
          let pageCode = head.Replace("@acme/ui", "./kit") + editBody + removeBody + pageBody
          let kit = "type Id = { \"data-ui-id\"?: string };\nexport const Button = (r: Id) => <button data-ui-id={r[\"data-ui-id\"]} style={{ color: \"#fff\" }} />;"
          // the import is wrong (not the package), and that is all that is found: nothing from the kit's own markup
          equal [ "import"; "import"; "import" ] (split [ "src/kit.tsx", kit ] pageCode) "findings"
      "popup check: a popup file the page imports that is not there yet does not make its ids missing, but unspecified ids still count", fun () ->
          let pageCode = head + "import { EditDialog } from \"./EditDialog\";\n" + removeBody + pageBody
          equal [] (split [] pageCode) "lenient while an import cannot be read"
          equal [ "unspecified-id" ] (split [] (pageCode + "const x = <Button data-ui-id=\"nope\" />;")) "still an id in no spec"
      "popup check: the same id in the same popup twice is a duplicate", fun () ->
          let twice = removeBody.Replace("<Button data-ui-id=\"cancel\" />", "<Button data-ui-id=\"cancel\" /><Button data-ui-id=\"cancel\" />")
          // cancel is declared by two popups, so two occurrences are allowed; a third is a duplicate whoever wrote it
          equal [ "duplicate-id" ] (rulesOf (head + editBody + twice + pageBody)) "three cancels"
          equal [ "duplicate-id" ] (rulesOf (head + editBody + removeBody + pageBody + "const y = <Button data-ui-id=\"confirm\" />;")) "a second confirm (declared once)"
      "popup check: a duplicate id inside the page itself is a duplicate", fun () ->
          equal [ "duplicate-id" ] (rulesOf (head + editBody + removeBody + pageBody.Replace("<Button data-ui-id=\"add\" />", "<Button data-ui-id=\"add\" /><Button data-ui-id=\"add\" />"))) "findings"
      "popup check: an id in no spec is unspecified", fun () ->
          equal [ "unspecified-id" ] (rulesOf (head + editBody + removeBody + pageBody + "const z = <Button data-ui-id=\"bogus\" />;")) "findings"
      "popup check: a popup's id that is not rendered anywhere is missing", fun () ->
          let noSave = editBody.Replace("<Button data-ui-id=\"save\" />", "")
          equal [ "placement-missing" ] (rulesOf (head + noSave + removeBody + pageBody)) "findings"
          check (detailsOf (head + noSave + removeBody + pageBody) |> List.exists (fun d -> d.Contains "'save'")) "names save"
      "popup check: a page id that is not rendered is still missing", fun () ->
          equal [ "placement-missing" ] (rulesOf (head + editBody + removeBody + pageBody.Replace("<Button data-ui-id=\"add\" />", ""))) "findings"
      "popup check: a popup control of the wrong component is a placement-component finding", fun () ->
          equal [ "placement-component" ] (rulesOf (head + editBody.Replace("<TextField data-ui-id=\"name\" />", "<PageHeader data-ui-id=\"name\" />") + removeBody + pageBody)) "findings"
      "popup check: a wrong import inside a popup file is found", fun () ->
          let pageCode = head + "import { EditDialog } from \"./EditDialog\";\n" + removeBody + pageBody
          let bad = "import { Button, TextField } from \"./mock-ui\";\nexport " + editBody
          equal [ "import"; "import" ] (split [ "src/EditDialog.tsx", bad ] pageCode) "both components come from the wrong module"
      "popup check: a page without popups is judged exactly as before", fun () ->
          let one = head + pageBody
          equal [] (UiCodeCheck.checkPage page [] false manifests one |> List.map (fun p -> p.Rule)) "good"
          equal [ "unspecified-id" ] (UiCodeCheck.checkPage page [] false manifests (one + "const q = <Button data-ui-id=\"cancel\" />;") |> List.map (fun p -> p.Rule)) "a popup id on a page with no popups"
          equal (UiCodeCheck.check page manifests (one + one)) (UiCodeCheck.checkPage page [] false manifests (one + one)) "same function"
      "blame: only the tasks that write the page are blamed, the element's other tasks are not", fun () ->
          let el = { Id = ElementId "E1"; Name = "OrdersPage"; CodeAreas = []; Risk = Low; InScope = true; Repo = None; Why = None; Gaps = []; Kind = None }
          let tk id writes =
              { Id = TaskId id; Title = ""; Instructions = ""; Elements = [ ElementId "E1" ]; Writes = writes |> List.map PathPattern.createOrFail
                TestWrites = []; DependsOn = []; Covers = []; Verify = []; Unit = None }
          let plan = [ tk "T-1" [ "src/api/**" ]; tk "T-2" [ "src/components/**" ]; tk "T-3" [ "src/OrdersPage.tsx" ]; tk "T-4" [ "src/hooks/**" ] ]
          equal [ TaskId "T-3" ] (snd (UiBlame.tasks [ el ] plan "OrdersPage" "src/OrdersPage.tsx")) "the page writer"
          equal [ TaskId "T-1"; TaskId "T-2"; TaskId "T-3"; TaskId "T-4" ] (snd (UiBlame.tasks [ el ] plan "OrdersPage" "src/elsewhere.tsx")) "owner unknown: every task of the element" ]
