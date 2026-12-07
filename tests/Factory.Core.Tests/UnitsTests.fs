module Factory.Core.Tests.UnitsTests

open Factory.Core
open Factory.Core.Tests.Support

let private examples = System.IO.Path.Combine(__SOURCE_DIRECTORY__, "..", "..", "examples", "fares-v3")
let private baseHandover =
    match Json.parseHandover (System.IO.File.ReadAllText(System.IO.Path.Combine(examples, "handover.json"))) with
    | Ok h -> h
    | Error es -> failwithf "%A" es
let private plan =
    match Json.parsePlan (System.IO.File.ReadAllText(System.IO.Path.Combine(examples, "plan.json"))) with
    | Ok p -> p
    | Error es -> failwithf "%A" es

let private unit' id kind order jira touches : HandoverUnit =
    { Id = id; Kind = kind; Order = order; Jira = jira; Requirements = []; Elements = []; InScope = []; Touches = touches }

/// Three units over the example's elements; the units are listed out of order on purpose (order decides, not the list).
let private units =
    [ unit' "wi-escalate" "item" 3 None [ "Fares Platform/Escalation Worker" ]
      unit' "RE-2" "requirement" 2 (Some "ORD-2") [ "Fares API" ] // by name
      unit' "wi-bookings" "item" 1 (Some "ORD-1") [ "Fares Platform/Bookings DB" ] ]

let private change = { baseHandover with Change = Some "orders-module"; Units = units }
let private validated h p = match PlanValidator.validate h p with Ok v -> v | Error es -> failwithf "%A" (es |> List.map PlanError.describe)
let private task (vp: ValidatedPlan) id = vp.Plan.Tasks |> List.find (fun t -> t.Id = TaskId id)
let private deps (vp: ValidatedPlan) id = (task vp id).DependsOn |> List.map (fun d -> d.Value) |> List.sort

let tests : (string * (unit -> unit)) list =
    [ "units: every task is assigned to the unit that touches its element, by id or by name", fun () ->
          let vp = validated change plan
          equal [ "T-001", Some "wi-bookings"; "T-002", Some "RE-2"; "T-003", Some "wi-escalate"; "T-004", Some "wi-bookings" ]
              (vp.Plan.Tasks |> List.map (fun t -> t.Id.Value, t.Unit)) "units"
      "units: unit N's tasks depend on unit N-1's last task, so the units build strictly in order", fun () ->
          let vp = validated change plan
          equal [] (deps vp "T-001") "the first unit depends on nothing"
          equal [ "T-001"; "T-004" ] (deps vp "T-002") "unit 2 waits for unit 1's last task (T-004), keeping its own"
          equal [ "T-001"; "T-002" ] (deps vp "T-003") "unit 3 waits for unit 2's last task (T-002)"
      "units: no wave holds two units, and a wave never runs ahead of the unit before it", fun () ->
          let d = Dispatcher.dispatch (validated change plan)
          let unitOf id = (task (validated change plan) id).Unit
          for w in d.Waves do
              let us = w.Teams |> List.collect (fun t -> t.Tasks) |> List.map (fun t -> unitOf t.Id.Value) |> List.distinct
              equal 1 us.Length $"wave {w.Index} holds one unit"
          let order = d.Waves |> List.collect (fun w -> w.Teams |> List.collect (fun t -> t.Tasks |> List.map (fun x -> unitOf x.Id.Value)))
          equal [ Some "wi-bookings"; Some "wi-bookings"; Some "RE-2"; Some "wi-escalate" ] order "waves run unit 1, 2, 3"
      "units: a handover with no units leaves the plan exactly as the planner wrote it", fun () ->
          let vp = validated baseHandover plan
          equal plan.Tasks vp.Plan.Tasks "unchanged"
          check (vp.Plan.Tasks |> List.forall (fun t -> t.Unit.IsNone)) "no unit"
      "units: a task no unit touches, names or scopes is refused with its id", fun () ->
          let two = { change with Units = units |> List.filter (fun u -> u.Id <> "wi-escalate") }
          match PlanValidator.validate two plan with
          | Error es -> check (es = [ NoUnit(TaskId "T-003") ]) $"{es}"; check (PlanError.describe es.Head |> fun s -> s.Contains "belongs to no unit") "says so"
          | Ok _ -> failwith "accepted"
      "units: a touching unit beats one that only has the element in scope, and the earliest wins a tie", fun () ->
          let shared = { unit' "first" "item" 1 None [] with InScope = [ "Fares Platform/Fares API" ] }
          let second = unit' "second" "item" 2 None [ "Fares Platform/Fares API" ]
          let t = plan.Tasks |> List.find (fun t -> t.Id.Value = "T-002")
          let h = { baseHandover with Units = [ shared; second ] }
          equal (Some "second") (Units.assign h t) "touch beats scope"
          equal (Some "first") (Units.assign { h with Units = [ shared; { second with Touches = []; InScope = [ "Fares Platform/Fares API" ] } ] } t) "tie: earliest"
      "units: a plan that makes an earlier unit wait on a later one is a dependency cycle", fun () ->
          let backwards = { plan with Tasks = plan.Tasks |> List.map (fun t -> if t.Id.Value = "T-001" then { t with DependsOn = [ TaskId "T-002" ] } else t) }
          match PlanValidator.validate change backwards with
          | Error es -> check (es |> List.exists (function DependencyCycle _ -> true | _ -> false)) "cycle named"
          | Ok _ -> failwith "accepted"
      "units: a single unit takes every task", fun () ->
          let vp = validated { baseHandover with Units = [ unit' "wi-only" "item" 1 None [] ] } plan
          check (vp.Plan.Tasks |> List.forall (fun t -> t.Unit = Some "wi-only")) "all in the one unit"
          equal (plan.Tasks |> List.map (fun t -> t.DependsOn)) (vp.Plan.Tasks |> List.map (fun t -> t.DependsOn)) "no extra dependencies"
      "units: the handover JSON carries change and units only when there are some, and reads them back", fun () ->
          let text = Json.writeHandover change
          check (text.Contains "\"change\"" && text.Contains "\"units\"") "written"
          match Json.parseHandover text with
          | Ok back -> equal change.Change back.Change "change"; equal (Units.ordered change) (Units.ordered back) "units"
          | Error es -> failwithf "%A" es
          let plain = Json.writeHandover baseHandover
          check (not (plain.Contains "\"change\"") && not (plain.Contains "\"units\"")) "absent for an old handover"
          match Json.parseHandover plain with
          | Ok back -> equal [] back.Units "no units"; equal None back.Change "no change"
          | Error es -> failwithf "%A" es ]
