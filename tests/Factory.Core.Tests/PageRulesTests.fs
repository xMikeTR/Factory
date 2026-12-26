module Factory.Core.Tests.PageRulesTests

open Factory.Core
open Factory.Core.Tests.Support

let private limits = { MaxTurns = 3; MaxVerifyAttempts = 2 }
let private outcome name code = { Name = name; ExitCode = code; DurationMs = 10L; OutputTail = "" }
let private red = match RedEvidence.Create([ outcome "a" 1 ], AssertionFailure) with Ok r -> r | Error e -> failwith e
let private approved = ReviewCompleted { Blocking = []; Advisory = []; Independence = Independent; TestsFrozen = false }
let private passedEvents =
    [ TestsAuthored red; TurnStarted Standard; TurnEnded; VerifyRequested; VerifyCompleted([ outcome "a" 0 ], [ outcome "a" 1 ]); approved ]

let private text (t: string) : UiText = { Path = $"ui/pack/{t}.json"; Sha256 = ""; Text = t }

let private popup (screen: string) (comp: string) (spec: string) (template: string) (modal: UiText list) : UiScreen =
    { Screen = screen; Component = comp; File = ""; Spec = { Path = "ui/specs/p.json"; Sha256 = ""; Text = spec }
      Template = { Path = "ui/pack/templates/dialog.json"; Sha256 = ""; Text = template }
      Components = []; Previews = []; Holdout = None; HoldoutCases = []; Planned = []; Machine = None; Paths = []; Overlays = []; ModalComponents = modal; MachineFile = None; MachineInfo = None; Layout = None }

let private page (overlays: string list) : UiScreen =
    { popup "orders" "OrdersPage" "{}" "{}" [] with File = "src/OrdersPage.tsx"; Overlays = overlays }

let private placed (p: UiScreen) (file: string) (movedFrom: string option) : UiScreen =
    { p with Layout = Some { File = file; Shared = false; Place = Some file; MovedFrom = movedFrom } }

let private modalSpec = """{"screen":"confirm","component":"ConfirmDialog","host":{"mode":"modal"},"slots":{}}"""
let private anchoredSpec = """{"screen":"menu","component":"MenuPopup","host":{"mode":"anchored"},"slots":{}}"""
let private sectionOf pages popups all = UiPageBrief.section all pages popups

let tests : (string * (unit -> unit)) list =
    [ "page rules: every rule has a plain line and a distinct name, and the list covers every case of the type", fun () ->
          let cases = Microsoft.FSharp.Reflection.FSharpType.GetUnionCases(typeof<PageRule>).Length
          equal cases PageRule.all.Length "all lists every rule"
          for r in PageRule.all do check (not (System.String.IsNullOrWhiteSpace(PageRule.line r))) $"no line for {PageRule.name r}"
          equal PageRule.all.Length (PageRule.all |> List.map PageRule.name |> List.distinct |> List.length) "distinct names"
      "page rules: the brief section carries the line of every rule", fun () ->
          let s = PageRule.section true
          for r in PageRule.all do check (s.Contains(PageRule.line r)) $"the section has no line for {PageRule.name r}"
      "page rules: the check names its findings by the rule names the brief is built from", fun () ->
          let manifests = [ """{"name":"Button","import":"@acme/ui"}""" ]
          let page = """{"screen":"orders","component":"OrdersPage","slots":{"main":[{"id":"add","component":"Button"}]}}"""
          let bad = "import { Button } from \"@acme/ui\";\nexport const A = () => <div style={{ color: \"#fff\" }}><button>x</button><Button data-ui-id=\"add\" /><Button data-ui-id=\"add\" /><Button data-ui-id=\"nope\" /></div>;\n"
          let seen = UiCodeCheck.checkPage page [] false manifests bad |> List.map (fun p -> p.Rule) |> List.distinct
          check (not seen.IsEmpty) "the sample has findings"
          let known = PageRule.all |> List.map PageRule.name
          for r in seen do check (List.contains r known) $"the check emits '{r}', which has no PageRule"
          for r in [ InlineStyle; RawElement; DuplicateId; UnspecifiedId ] do check (List.contains (PageRule.name r) seen) $"{PageRule.name r} not emitted"
      "page rules: per-file rules are the ones a single file's text decides", fun () ->
          equal [ "inline-style"; "raw-value"; "raw-element"; "import"; "uncatalogued" ] (PageRule.perFile |> List.map PageRule.name) "per file"
          check (not (PageRule.isPerFile "duplicate-id")) "ids need the whole text"
      "popup brief: a task that builds no page or popup gets no section", fun () ->
          equal None (sectionOf [] [] []) "none"
      "popup brief: a modal popup with a provider is told to use it per its manifest, never to hand-write a backdrop", fun () ->
          let p = popup "confirm" "ConfirmDialog" modalSpec "{}" [ text "Dialog" ]
          let s = (sectionOf [] [ p ] [ p ]).Value
          check (s.Contains "ui-contract/manifests/Dialog.json") s
          check (s.Contains "rather than hand-writing a backdrop") s
          check (s.Contains(PageRule.line InlineStyle)) "the rules are in it"
      "popup brief: a modal popup whose template provides the modal is told to use the layout component", fun () ->
          let tpl = """{"provides":["modal"],"layout":{"import":"@acme/ui","export":"Dialog"}}"""
          let p = popup "confirm" "ConfirmDialog" modalSpec tpl []
          match UiBrief.layoutOf tpl with
          | None -> () // the template shape is the registry's: when it reads no layout the case is the "none" one below
          | Some _ -> check ((sectionOf [] [ p ] [ p ]).Value.Contains "provides the modal behaviour") "template provider"
      "popup brief: a modal popup with no provider is told to leave the backdrop out and report it", fun () ->
          let p = popup "confirm" "ConfirmDialog" modalSpec "{}" []
          let s = (sectionOf [] [ p ] [ p ]).Value
          check (s.Contains "leave the backdrop out") s
          check (s.Contains "report that the pack has no modal provider") s
      "popup brief: an anchored popup gets the rules and no modal line", fun () ->
          let p = popup "menu" "MenuPopup" anchoredSpec "{}" []
          let s = (sectionOf [] [ p ] [ p ]).Value
          check (s.Contains(PageRule.line RawValue)) "the rules"
          check (not (s.Contains "Modal popups")) "no modal lines"
      "popup brief: a page's writer hears about the modal popups its page hosts", fun () ->
          let p = popup "confirm" "ConfirmDialog" modalSpec "{}" [ text "Dialog" ]
          let host = page [ "confirm" ]
          let s = (sectionOf [ host ] [] [ host; p ]).Value
          check (s.Contains "Popup `confirm` is modal") s
      "popup brief: a popup is built by the task that names its component as an element or writes a file named like it", fun () ->
          let p = popup "confirm" "ConfirmDialog" modalSpec "{}" []
          let host = page [ "confirm" ]
          equal [ "confirm" ] (UiPageBrief.popupsBuiltBy [ host; p ] [ "ConfirmDialog" ] [] |> List.map (fun s -> s.Screen)) "by element"
          equal [ "confirm" ] (UiPageBrief.popupsBuiltBy [ host; p ] [] [ "src/dialogs/ConfirmDialog.tsx" ] |> List.map (fun s -> s.Screen)) "by file"
          equal [] (UiPageBrief.popupsBuiltBy [ host; p ] [ "Other" ] [ "src/OrdersPage.tsx" ]) "not this task's"
      "popup brief: a popup with a Place is built by the task whose write pattern matches it, an element name alone does not", fun () ->
          let renew = placed (popup "renew" "RenewDialog" modalSpec "{}" []) "src/loans/popups/RenewDialog.tsx" None
          let host = page [ "renew" ]
          let built writes names = UiPageBrief.popupsBuiltBy [ host; renew ] names writes |> List.map (fun s -> s.Screen)
          equal [ "renew" ] (built [ "src/loans/popups/RenewDialog.tsx" ] []) "exact"
          equal [ "renew" ] (built [ "src/loans/popups/**" ] []) "glob"
          equal [] (built [ "src/other/RenewDialog.tsx" ] [ "RenewDialog" ]) "same stem and element name elsewhere"
          equal [] (built [ "src/loans/LoanList.tsx" ] [ "RenewDialog" ]) "element name alone"
          equal [] (built [ "src/[bad" ] []) "unparsable"
      "popup brief: a page's brief names the placed popup files and says to import them", fun () ->
          let renew = placed (popup "renew" "RenewDialog" modalSpec "{}" []) "src/loans/popups/RenewDialog.tsx" None
          let host = page [ "renew" ]
          let s = (sectionOf [ host ] [] [ host; renew ]).Value
          check (s.Contains "Popup files:") s
          check (s.Contains "Import `RenewDialog` from `src/loans/popups/RenewDialog.tsx`; other tasks built it, so do not rebuild or copy it.") s
          check (s.Contains "Put API calls in `src/data/`") s
      "popup brief: a popup's own task is told its file, and where it moves from", fun () ->
          let renew = placed (popup "renew" "RenewDialog" modalSpec "{}" []) "src/loans/popups/RenewDialog.tsx" (Some "src/loans/LoanList.tsx")
          let s = (sectionOf [] [ renew ] [ renew ]).Value
          check (s.Contains "Component `RenewDialog` of popup `renew` belongs in `src/loans/popups/RenewDialog.tsx`, exported by that name") s
          check (s.Contains "must not import the page or another popup") s
          check (s.Contains "It moves out of `src/loans/LoanList.tsx`: delete that file, or, if a file this task may not write still imports it, leave it as a one-line re-export of `src/loans/popups/RenewDialog.tsx`; update the imports within the paths this task may write.") s
          let plain = placed (popup "renew" "RenewDialog" modalSpec "{}" []) "src/loans/popups/RenewDialog.tsx" None
          check (not ((sectionOf [] [ plain ] [ plain ]).Value.Contains "moves out of")) "no move"
      "popup brief: no Place means no popup files block", fun () ->
          let renew = popup "renew" "RenewDialog" modalSpec "{}" []
          let host = page [ "renew" ]
          check (not ((sectionOf [ host ] [] [ host; renew ]).Value.Contains "Popup files")) "page"
          check (not ((sectionOf [] [ renew ] [ renew ]).Value.Contains "Popup files")) "popup"
      "overlay rules: placed overlays are named with their file, unplaced ones keep the old sentence", fun () ->
          let old = "They may be in the page's file or in a component file beside it that the page imports; the file-size limit applies to either."
          check ((UiBrief.overlayRules [ "renew"; "loan-menu" ]).Contains old) "no places"
          let r = UiBrief.overlayRulesPlaced UiBrief.Library [ "renew", "RenewDialog", "src/loans/popups/RenewDialog.tsx" ] [ "renew" ]
          check (r.Contains "`RenewDialog` of overlay `renew` is in `src/loans/popups/RenewDialog.tsx`. Import it from there, do not build it in the page's file.") r
          check (not (r.Contains "file-size limit")) "old sentence gone"
          let mixed = UiBrief.overlayRulesPlaced UiBrief.Library [ "renew", "RenewDialog", "src/loans/popups/RenewDialog.tsx" ] [ "renew"; "loan-menu" ]
          check (mixed.Contains "`loan-menu` may be in the page's file") mixed
      "popup brief: a modal popup built by its own task is told the dialog role, also without a backdrop, and that the outline is contents only", fun () ->
          let p = popup "invoice-delete" "DeleteInvoiceConfirm" """{"host":{"mode":"modal"}}""" "{}" []
          let s = (sectionOf [] [ p ] [ p ]).Value
          check (s.Contains "Popup `invoice-delete` (modal): its outermost element must carry `role=\"dialog\"` with `aria-modal=\"true\"`") s
          check (s.Contains "shows the popup's contents only, so this role on the wrapper is required and is not a deviation from it, also when the backdrop is left out") s
          check (s.Contains "do not add a second one") s
          check (s.Contains "leave the backdrop out") "the no-provider line stays"
          let withProvider = popup "invoice-delete" "DeleteInvoiceConfirm" """{"host":{"mode":"modal"}}""" "{}" [ text "Dialog" ]
          let s2 = (sectionOf [] [ withProvider ] [ withProvider ]).Value
          check (s2.Contains "must carry `role=\"dialog\"`") s2
          check (s2.Contains "rather than hand-writing a backdrop") s2
      "popup brief: an anchored popup built by its own task is told menu, listbox or dialog", fun () ->
          let p = popup "status-menu" "StatusMenu" """{"host":{"mode":"anchored"}}""" "{}" []
          let s = (sectionOf [] [ p ] [ p ]).Value
          check (s.Contains "Popup `status-menu` (anchored): its outermost element must carry `role=\"menu\"`, or `listbox` or `dialog`.") s
          check (not (s.Contains "aria-modal")) "no modal wording"
      "popup brief: the role wording is the one the page's overlay rules use", fun () ->
          let rules = UiBrief.overlayRules [ "status-menu" ]
          check (rules.Contains UiBrief.modalRoles) "modal"
          check (rules.Contains UiBrief.anchoredRoles) "anchored"
      "popup brief: a popup without a mode and the page's writer get no role line", fun () ->
          let p = popup "invoice-delete" "DeleteInvoiceConfirm" "{}" "{}" []
          check (not ((sectionOf [] [ p ] [ p ]).Value.Contains "Popup roles")) "no mode"
          let m = popup "invoice-delete" "DeleteInvoiceConfirm" """{"host":{"mode":"modal"}}""" "{}" []
          let host = page [ "invoice-delete" ]
          check (not ((sectionOf [ host ] [] [ host; m ]).Value.Contains "Popup roles")) "page writer"
      "layout rules: the four popup rules have names and lines, and the section states them only when popups have a place", fun () ->
          let four = [ PopupMissing; PopupMisplaced; PopupImportsPage; PopupImportsPopup ]
          equal [ "popup-missing"; "popup-misplaced"; "popup-imports-page"; "popup-imports-popup" ] (four |> List.map PageRule.name) "names"
          let withLayout, without = PageRule.section true, PageRule.section false
          for r in four do
              check (withLayout.Contains(PageRule.line r)) $"{PageRule.name r} in the layout section"
              check (not (without.Contains(PageRule.line r))) $"{PageRule.name r} not in the plain section"
          for r in PageRule.all |> List.filter (fun r -> not (List.contains r four)) do check (without.Contains(PageRule.line r)) "old rules stay"
          check (PageRule.isLayout "popup-missing" && not (PageRule.isLayout "import")) "isLayout"
      "layout rules: a brief without a placed popup is the old text, with one it adds the four lines", fun () ->
          let renew = popup "renew" "RenewDialog" modalSpec "{}" []
          let host = page [ "renew" ]
          let plain = (sectionOf [ host ] [] [ host; renew ]).Value
          check (not (plain.Contains "popup-file")) "no layout lines"
          for r in [ PopupMissing; PopupMisplaced; PopupImportsPage; PopupImportsPopup ] do check (not (plain.Contains(PageRule.line r))) "plain"
          let placedRenew = placed renew "src/loans/popups/RenewDialog.tsx" None
          let s = (sectionOf [ host ] [] [ host; placedRenew ]).Value
          for r in [ PopupMissing; PopupMisplaced; PopupImportsPage; PopupImportsPopup ] do check (s.Contains(PageRule.line r)) "layout"
      "popup brief: the file-size and API sentence is said once however many popups the page imports", fun () ->
          let a = placed (popup "renew" "RenewDialog" modalSpec "{}" []) "src/loans/popups/RenewDialog.tsx" None
          let b = placed (popup "fine" "FineDialog" modalSpec "{}" []) "src/loans/popups/FineDialog.tsx" None
          let host = page [ "renew"; "fine" ]
          let s = (sectionOf [ host ] [] [ host; a; b ]).Value
          equal 1 (System.Text.RegularExpressions.Regex.Matches(s, "Keep the page's file to layout and wiring").Count) "once"
          check (s.Contains "Import `RenewDialog`" && s.Contains "Import `FineDialog`") s
      "export state: default, named, listed and aliased exports all count", fun () ->
          for code in [ "export default function RenewDialog() {}"; "export default RenewDialog;"; "export const RenewDialog = () => null;"
                        "export function RenewDialog() {}"; "export class RenewDialog {}"; "const R = 1;\nexport { R as RenewDialog };"
                        "function RenewDialog() {}\nexport { RenewDialog };"; "export { RenewDialog } from './x';"; "export type { RenewDialog } from './x';"
                        "export async function RenewDialog() {}" ] do
              equal Exports (UiPopupLayout.exportState "RenewDialog" code) code
      "export state: wildcard, re-export and commonjs forms are unknown, not a missing export", fun () ->
          for code in [ "export * from './x';"; "export { Other } from './y';"; "module.exports = { RenewDialog };"; "exports.RenewDialog = 1;" ] do
              equal Unknown (UiPopupLayout.exportState "RenewDialog" code) code
      "export state: a file that clearly exports something else, or nothing, has no export", fun () ->
          equal NoExport (UiPopupLayout.exportState "RenewDialog" "export const Other = 1;") "other"
          equal NoExport (UiPopupLayout.exportState "RenewDialog" "const RenewDialog = () => null;") "not exported"
          equal NoExport (UiPopupLayout.exportState "RenewDialog" "export const RenewDialogs = 1;") "prefix only"
      "layout text: declares and carries ids read the code", fun () ->
          check (UiPopupLayout.declares "RenewDialog" "const RenewDialog = () => <div/>;") "const"
          check (UiPopupLayout.declares "RenewDialog" "export function RenewDialog() {}") "function"
          check (not (UiPopupLayout.declares "RenewDialog" "import { RenewDialog } from './x';")) "import is not a declaration"
          check (UiPopupLayout.carriesIds [ "ok"; "no" ] "<B data-ui-id=\"ok\"/><B data-ui-id='no'/>") "all"
          check (not (UiPopupLayout.carriesIds [ "ok"; "no" ] "<B data-ui-id=\"ok\"/>")) "one missing"
          check (not (UiPopupLayout.carriesIds [] "<B data-ui-id=\"ok\"/>")) "none asked"
      "import walk: reports every reached local file with its chain, stops at a boundary, and reachedFiles is unchanged", fun () ->
          let files =
              Map.ofList [ "src/A.tsx", "import { H } from './h';\nimport type { T } from './page';"
                           "src/h.ts", "import { P } from './deep/p';\nimport '@/alias';"
                           "src/deep/p.ts", "export const P = 1;"
                           "src/page.tsx", "import { Z } from './z'; export const X = <i data-ui-id=\"x\"/>;"
                           "src/z.ts", "export const Z = 1;" ]
          let read p = Map.tryFind p files
          let reached, unresolved = UiPageIds.walkLocal read (fun p -> p = "src/page.tsx") "src/A.tsx" files["src/A.tsx"]
          check unresolved "alias unresolved"
          equal [ "src/h.ts"; "src/deep/p.ts"; "src/page.tsx" ] (reached |> List.map (fun (p, _, _) -> p)) "order"
          equal [ "src/A.tsx"; "src/h.ts"; "src/deep/p.ts" ] (reached |> List.pick (fun (p, _, c) -> if p = "src/deep/p.ts" then Some c else None)) "chain"
          check (not (reached |> List.exists (fun (p, _, _) -> p = "src/z.ts"))) "not read past the boundary"
          let old, _ = UiPageIds.reachedFiles read "src/A.tsx" files["src/A.tsx"]
          equal [ "src/A.tsx"; "src/page.tsx" ] (old |> List.map fst) "only files with ids join, page first"
      "task state: a passed task sent back becomes ready for the implementer with fresh progress", fun () ->
          match TaskState.replay limits (passedEvents @ [ Reopened "the page found inline-style in your file" ]) with
          | Ok(Ready(p, Implementer r)) ->
              equal { Turns = 0; VerifyAttempts = 0; ReviewRounds = 0; OpenFindings = [] } p "progress"
              equal red r "the red evidence stays"
          | other -> failwithf "%A" other
      "task state: a reopened task can pass again and be reopened again", fun () ->
          let again = [ Reopened "f"; TurnStarted Standard; TurnEnded; VerifyRequested; VerifyCompleted([ outcome "a" 0 ], [ outcome "a" 1 ]); approved ]
          check (match TaskState.replay limits (passedEvents @ again) with Ok(Passed _) -> true | _ -> false) "passed again"
          check (match TaskState.replay limits (passedEvents @ again @ [ Reopened "g" ]) with Ok(Ready _) -> true | _ -> false) "and again"
      "task state: reopening is legal only from Passed", fun () ->
          check (match TaskState.replay limits [ Reopened "x" ] with Error _ -> true | _ -> false) "from queued"
          check (match TaskState.replay limits (passedEvents |> List.take 4 |> fun e -> e @ [ Reopened "x" ]) with Error _ -> true | _ -> false) "from verifying"
      "task state: every other event stays illegal on a passed task", fun () ->
          for ev in [ TurnStarted Standard; TurnEnded; VerifyRequested; approved ] do
              check (match TaskState.replay limits (passedEvents @ [ ev ]) with Error _ -> true | _ -> false) $"{ev} on Passed"
      "task state: a ledger without a reopened row replays as it did", fun () ->
          check (match TaskState.replay limits passedEvents with Ok(Passed _) -> true | _ -> false) "passed"
      "task state: the reopened event survives the ledger's encoding", fun () ->
          let ev = Reopened "inline-style in src/dialogs/Confirm.tsx:12"
          match Json.decodeTaskEvent (Json.encodeTaskEvent ev) with
          | Ok back -> equal ev back "round trip"
          | Error es -> failwithf "%A" es
      "task state: a passed task sent back is in flight again for the registry's counts", fun () ->
          let payloads = (passedEvents @ [ Reopened "f" ]) |> List.map Json.encodeTaskEvent
          let view = Core.TaskProgress(limits, payloads)
          equal "implementing" view.Phase "phase"
          check view.HasCounts "counts" ]
