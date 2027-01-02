namespace Factory.Core

/// Why some tasks re-run: the kind of change (`Input`), which one and how (`Id`), and the tasks it re-runs, in plan order.
type RerunReason = { Input: string; Id: string; Tasks: TaskId list }

/// What a re-frozen handover changes for an existing plan. Changed: decisions added, removed, or with a different statement, binds or
/// checks (in id order). Rerun: the plan's tasks that any change reaches (in plan order). Reasons: each change and the tasks it
/// reaches. Redraft: why the old plan cannot be reused at all (an element added or removed, a changed one no task covers, another
/// work item or scope); empty when the plan can be reused and only `Rerun` runs.
type Regeneration =
    { Changed: DecisionId list
      Rerun: TaskId list
      Reasons: RerunReason list
      Redraft: string list }

[<RequireQualifiedAccess>]
module Regeneration =

    /// Tasks that cover a changed decision or touch an element one binds, before or after the change (as in the first version).
    let private decisionReasons (before: Handover) (after: Handover) (plan: Plan) : DecisionId list * RerunReason list =
        let byId (h: Handover) = h.Decisions |> List.map (fun d -> d.Id, d) |> Map.ofList
        let b, a = byId before, byId after
        let changed =
            Set.union (Set.ofSeq b.Keys) (Set.ofSeq a.Keys)
            |> Set.filter (fun id -> Map.tryFind id b <> Map.tryFind id a)
            |> Set.toList
            |> List.sortBy (fun id -> id.Value)
        let reason (d: DecisionId) =
            let bound = [ Map.tryFind d b; Map.tryFind d a ] |> List.choose Operators.id |> List.collect (fun x -> x.Binds) |> Set.ofList
            let tasks =
                plan.Tasks
                |> List.filter (fun t -> List.contains d t.Covers || t.Elements |> List.exists bound.Contains)
                |> List.map (fun t -> t.Id)
            { Input = "decision"; Id = d.Value; Tasks = tasks }
        changed, changed |> List.map reason

    /// A change reaches a task that works on an element it names (or a part or parent of one); an untied change reaches every task.
    let private reach (plan: Plan) (c: DesignChange) : RerunReason =
        let touches (t: PlannedTask) (els: ElementId list) =
            t.Elements |> List.exists (fun te -> els |> List.exists (fun e -> RelationshipBrief.related te.Value e.Value))
        let tasks =
            match c.Elements with
            | None -> plan.Tasks
            | Some els -> plan.Tasks |> List.filter (fun t -> touches t els)
        { Input = c.Input; Id = c.Id; Tasks = tasks |> List.map (fun t -> t.Id) }

    /// Why the old plan cannot be reused for the new design; empty when it can.
    let redraft (before: Handover) (after: Handover) (plan: Plan) : string list =
        DesignChanges.redraftReasons before after
        @ DesignChanges.uncoveredChanged before after (plan.Tasks |> List.collect (fun t -> t.Elements))

    /// Every input of the design drives a re-run (DesignChanges lists them; a test checks none is forgotten): a task re-runs when a
    /// change reaches an element it works on, and an untied change re-runs every task. The dependents of a re-run task do not re-run
    /// unless a change reaches them; integration verify still runs the whole suite. Equal designs re-run nothing.
    let between (before: Handover) (after: Handover) (plan: Plan) : Regeneration =
        let changed, decisions = decisionReasons before after plan
        let reasons = (decisions @ (DesignChanges.between before after |> List.map (reach plan))) |> List.filter (fun r -> not r.Tasks.IsEmpty)
        let hit = reasons |> List.collect (fun r -> r.Tasks) |> Set.ofList
        { Changed = changed
          Rerun = plan.Tasks |> List.map (fun t -> t.Id) |> List.filter hit.Contains
          Reasons = reasons
          Redraft = redraft before after plan }

    /// One line per task and reason, for the person: `T-003 re-runs: relationship changed: timeout on A -> B`. In plan order.
    let lines (r: Regeneration) : string list =
        r.Reasons |> List.collect (fun x -> x.Tasks |> List.map (fun t -> $"{t.Value} re-runs: {x.Input} changed: {x.Id}")) |> List.sort
