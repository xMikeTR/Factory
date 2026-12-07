namespace Factory.Core

/// A change handover builds its units one after another (handover.yaml `units`, by `order`). This assigns each planned task to a
/// unit and orders the units strictly: every task of unit N depends on the last task(s) of the unit before it, so waves (which
/// run teams in parallel) only ever hold one unit's work. Pure; the planner agent is never asked to do it.
[<RequireQualifiedAccess>]
module Units =

    /// The units in build order (ties by id).
    let ordered (h: Handover) : HandoverUnit list = h.Units |> List.sortBy (fun u -> u.Order, u.Id)

    /// A unit lists an element by id or by name.
    let private mentions (h: Handover) (listed: string list) (e: ElementId) =
        let name = h.Elements |> List.tryFind (fun x -> x.Id = e) |> Option.map (fun x -> x.Name)
        listed |> List.exists (fun x -> x = e.Value || Some x = name)

    /// The unit a task belongs to. A unit that touches one of the task's elements wins over one that merely names it, which wins
    /// over one that only has it in scope; the earliest unit wins a tie (shared code is built where it is first needed).
    /// With a single unit every task is its unit's. None when no unit has any of the task's elements.
    let assign (h: Handover) (t: PlannedTask) : string option =
        match ordered h with
        | [] -> None
        | [ only ] -> Some only.Id
        | units ->
            let first pick = units |> List.tryFind (fun u -> t.Elements |> List.exists (mentions h (pick u)))
            first (fun u -> u.Touches)
            |> Option.orElse (first (fun u -> u.Elements))
            |> Option.orElse (first (fun u -> u.InScope))
            |> Option.map (fun u -> u.Id)

    /// Tasks tagged with their unit, and chained: each task of a unit depends on the sink tasks (those no other task of the unit
    /// depends on, normally the one last task) of the nearest earlier unit that has tasks. Error: the tasks no unit claims.
    /// A handover with no units gives the plan back untouched.
    let apply (h: Handover) (plan: Plan) : Result<Plan, TaskId list> =
        if h.Units.IsEmpty then Ok plan
        else
            let tagged = plan.Tasks |> List.map (fun t -> { t with Unit = assign h t })
            match tagged |> List.filter (fun t -> t.Unit.IsNone) |> List.map (fun t -> t.Id) with
            | [] ->
                let tasksOf id = tagged |> List.filter (fun t -> t.Unit = Some id)
                let sinks (ts: PlannedTask list) =
                    let depended = ts |> List.collect (fun t -> t.DependsOn) |> Set.ofList
                    ts |> List.map (fun t -> t.Id) |> List.filter (fun id -> not (depended.Contains id))
                let before =
                    ordered h
                    |> List.fold (fun (prev: TaskId list, acc: Map<string, TaskId list>) u ->
                        match tasksOf u.Id with
                        | [] -> prev, acc
                        | ts -> sinks ts, acc.Add(u.Id, prev)) ([], Map.empty)
                    |> snd
                let chained =
                    tagged
                    |> List.map (fun t ->
                        let gate = before |> Map.tryFind t.Unit.Value |> Option.defaultValue []
                        { t with DependsOn = t.DependsOn @ (gate |> List.filter (fun g -> not (List.contains g t.DependsOn))) })
                Ok { plan with Tasks = chained }
            | unclaimed -> Error unclaimed
