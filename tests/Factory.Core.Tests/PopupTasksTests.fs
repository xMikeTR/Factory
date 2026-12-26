module Factory.Core.Tests.PopupTasksTests

open Factory.Core
open Factory.Core.Tests.Support

// Library loans: LoanList hosts RenewDialog and ReturnMenu; MemberCard hosts nothing here.
let private examples = System.IO.Path.Combine(__SOURCE_DIRECTORY__, "..", "..", "examples", "fares-v3")
let private baseHandover =
    match Json.parseHandover (System.IO.File.ReadAllText(System.IO.Path.Combine(examples, "handover.json"))) with
    | Ok h -> h
    | Error es -> failwithf "%A" es
let private template = (match Json.parsePlan (System.IO.File.ReadAllText(System.IO.Path.Combine(examples, "plan.json"))) with Ok p -> p | Error es -> failwithf "%A" es).Tasks.Head

let private p = PathPattern.createOrFail
let private el id repo areas = { baseHandover.Elements.Head with Id = ElementId id; CodeAreas = areas |> List.map p; Repo = repo; InScope = true }
let private handover = { baseHandover with Elements = [ el "ui" None [ "src/loans/**" ]; el "api" (Some "Api") [ "api/**" ] ]; ProtectedPaths = [] }
let private tk id elements writes deps = { template with Id = TaskId id; Elements = [ ElementId elements ]; Writes = writes |> List.map p; DependsOn = deps |> List.map TaskId }
let private plan tasks = { HandoverId = handover.Id; HandoverDigest = handover.Digest; Tasks = tasks }

let private page = "src/loans/LoanList.tsx"
let private renew = "src/loans/RenewDialog.tsx"
let private ret = "src/loans/ReturnMenu.tsx"
let private popup f ps = { File = f; Popups = ps; Hosts = [ page ]; Repo = None; MovedFrom = None }
let private both = [ popup renew [ "RenewDialog" ]; popup ret [ "ReturnMenu" ] ]
let private good = [ tk "T-1" "ui" [ renew; "src/loans/RenewDialog*.tsx" ] []; tk "T-2" "ui" [ ret ] []; tk "T-3" "ui" [ page ] [ "T-1"; "T-2" ] ]
let private findings popups tasks = PopupTasks.check handover popups (plan tasks)

let tests : (string * (unit -> unit)) list =
    [ "popup tasks: one task per popup file, helpers beside it, page task after them: no findings", fun () ->
          equal [] (findings both good) "findings"
      "popup tasks: no task writes the file", fun () ->
          let fs = findings both (good |> List.filter (fun t -> t.Id <> TaskId "T-2") |> List.map (fun t -> if t.Id = TaskId "T-3" then { t with DependsOn = [ TaskId "T-1" ] } else t))
          equal [ PopupTasks.Finding.Writers(ret, [ "ReturnMenu" ], []) ] fs "findings"
          let text = PopupTasks.describe fs.Head
          check (text.Contains ret && text.Contains "ReturnMenu" && text.Contains "Add one task") "message names the file, the popup and what to do"
      "popup tasks: two tasks write the file, a broad glob counts as writing it", fun () ->
          let tasks = good @ [ tk "T-4" "ui" [ "src/loans/*Menu.tsx" ] [] ]
          equal [ PopupTasks.Finding.Writers(ret, [ "ReturnMenu" ], [ TaskId "T-2"; TaskId "T-4" ]) ] (findings both tasks) "findings"
          check ((PopupTasks.describe (findings both tasks).Head).Contains "T-2, T-4") "message names the tasks"
      "popup tasks: one task writes two popup files, or a popup file and its page", fun () ->
          let one = [ tk "T-1" "ui" [ renew; ret ] []; tk "T-3" "ui" [ page ] [ "T-1" ] ]
          check (findings both one |> List.forall (function PopupTasks.Finding.Writers _ -> false | _ -> true)) "each file has its one writer"
          check (findings both one |> List.contains (PopupTasks.Finding.SharedTask(TaskId "T-1", [ renew; ret ]))) "two popup files in one task"
          let withPage = [ tk "T-1" "ui" [ renew; page ] []; tk "T-2" "ui" [ ret ] [] ]
          check (findings both withPage |> List.contains (PopupTasks.Finding.SharedTask(TaskId "T-1", [ renew; page ]))) "popup and its page"
          // a glob over the whole folder is the same mistake
          check (findings both [ tk "T-1" "ui" [ "src/loans/**" ] [] ] |> List.exists (function PopupTasks.Finding.SharedTask _ -> true | _ -> false)) "broad glob"
      "popup tasks: the page task must depend on the popup task, directly or through another task", fun () ->
          let late = good |> List.map (fun t -> if t.Id = TaskId "T-3" then { t with DependsOn = [ TaskId "T-1" ] } else t)
          equal [ PopupTasks.Finding.PageBeforePopup(page, TaskId "T-3", [ TaskId "T-2" ], ret, [ "ReturnMenu" ]) ] (findings both late) "direct"
          let viaOther = [ tk "T-1" "ui" [ renew ] []; tk "T-2" "ui" [ ret ] []; tk "T-5" "ui" [ "src/loans/data/*.ts" ] [ "T-1"; "T-2" ]; tk "T-3" "ui" [ page ] [ "T-5" ] ]
          equal [] (findings both viaOther) "through another task"
          // no page task in the plan: nothing to order
          equal [] (findings both (good |> List.filter (fun t -> t.Id <> TaskId "T-3"))) "no page task"
      "popup tasks: two popups in one component are one file and one task", fun () ->
          let one = [ { popup renew [ "RenewDialog"; "RenewLongDialog" ] with Hosts = [ page ] } ]
          equal [] (findings one [ tk "T-1" "ui" [ renew ] []; tk "T-3" "ui" [ page ] [ "T-1" ] ]) "one task"
      "popup tasks: a file outside every code area gets no finding, however the plan looks", fun () ->
          let kept = [ popup "legacy/RenewDialog.tsx" [ "RenewDialog" ] ]
          equal [] (findings kept [ tk "T-3" "ui" [ page ] [] ]) "outside the areas"
          let protectedH = { handover with ProtectedPaths = [ p "src/loans/**" ] }
          equal [] (PopupTasks.check protectedH both (plan [ tk "T-3" "ui" [ page ] [] ])) "protected"
      "popup tasks: a handover without popups or places adds no errors, and an existing plan still validates", fun () ->
          equal [] (findings [] good) "no popups"
          let ok = PlanValidator.validateWithPopups [] [] [] [] 0 baseHandover { HandoverId = baseHandover.Id; HandoverDigest = baseHandover.Digest; Tasks = (match Json.parsePlan (System.IO.File.ReadAllText(System.IO.Path.Combine(examples, "plan.json"))) with Ok p -> p.Tasks | Error _ -> []) }
          check (match ok with Ok _ -> true | Error _ -> false) "example plan validates"
      "popup tasks: the plan check refuses, the resume path (no popup files given) does not", fun () ->
          let bad = plan [ tk "T-3" "ui" [ page ] [] ]
          let made = PlanValidator.validateWithPopups [] [] both [] 0 handover bad
          check (match made with Error es -> es |> List.exists (function PopupPlan _ -> true | _ -> false) | Ok _ -> false) "refused when made"
          let resumed = PlanValidator.validateWithPages [] [] handover bad
          check (match resumed with Error es -> es |> List.forall (function PopupPlan _ -> false | _ -> true) | Ok _ -> true) "not refused on resume"
      "popup tasks: split repos, a task only answers for a file in its own repo", fun () ->
          // the popup file lives in the Api repo; a Ui-repo task with the same path does not write it
          let inApi = [ { popup renew [ "RenewDialog" ] with Repo = Some "Api" } ]
          let h = { handover with Elements = [ el "ui" (Some "Ui") [ "src/loans/**" ]; el "api" (Some "Api") [ "src/loans/**" ] ] }
          let ui = tk "T-1" "ui" [ renew ] []
          equal [ PopupTasks.Finding.Writers(renew, [ "RenewDialog" ], []) ] (PopupTasks.check h inApi (plan [ ui ])) "wrong repo"
          equal [] (PopupTasks.check h inApi (plan [ tk "T-1" "api" [ renew ] [] ])) "right repo"
      "popup tasks: a moved popup's task must also write the old file", fun () ->
          let old = "src/loans/LoanDialogs.tsx"
          let moved = [ { popup renew [ "RenewDialog" ] with MovedFrom = Some old } ]
          let withOld = [ tk "T-1" "ui" [ renew; old ] []; tk "T-3" "ui" [ page ] [ "T-1" ] ]
          equal [] (findings moved withOld) "correct plan: no finding at all"
          let without = [ tk "T-1" "ui" [ renew ] []; tk "T-3" "ui" [ page ] [ "T-1" ] ]
          let fs = findings moved without
          equal [ PopupTasks.Finding.OldFileNotWritten(renew, old, [ TaskId "T-1" ]) ] fs "refused"
          check ((PopupTasks.describe fs.Head).Contains old) "message names the old path"
          // the host page as the old file: the page task removes it, no demand on the popup task
          equal [] (findings [ { popup renew [ "RenewDialog" ] with MovedFrom = Some page } ] without) "old file is the page"
          // an old file no task may write: no demand
          let h = { handover with ProtectedPaths = [ p old ] }
          equal [] (PopupTasks.check h moved (plan without)) "not writable"
          // writing the old file when it is the page: no SharedTask either
          equal [] (findings [ { popup renew [ "RenewDialog" ] with MovedFrom = Some page } ] [ tk "T-1" "ui" [ renew; page ] [] ]) "page write is not shared" ]
