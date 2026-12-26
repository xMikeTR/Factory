namespace Factory.Core

/// A popup file the run decided (`UiScreen.Layout.Place`) that the plan must build: `Popups` are the screens in it (popups with the same
/// place share one file), `Hosts` the page files that render them, `Repo` the repo the file lives in (None: single repo or unknown).
/// `MovedFrom` is the file the popup leaves, when it moves. The caller reads the base branch to decide which files need building.
type PopupFile = { File: string; Popups: string list; Hosts: string list; Repo: string option; MovedFrom: string option }

/// One task per popup file, and the page task after them. Pure: checked on the plan only when it is made, like PageNotWritten.
[<RequireQualifiedAccess>]
module PopupTasks =
    type Finding =
        /// No task, or more than one, writes the popup file.
        | Writers of file: string * popups: string list * tasks: TaskId list
        /// One task writes two files that each need their own task (two popup files, or a popup file and the page that hosts it).
        | SharedTask of TaskId * files: string list
        /// The task that writes the hosting page does not depend on the task that writes the popup file.
        /// The popup moves out of a file a task may write, and its own task does not write that old file (so it could not remove it).
        | OldFileNotWritten of file: string * old: string * tasks: TaskId list
        | PageBeforePopup of page: string * pageTask: TaskId * popupTasks: TaskId list * file: string * popups: string list

    let private ancestors (byId: Map<TaskId, PlannedTask>) (task: PlannedTask) : Set<TaskId> =
        let rec go (seen: Set<TaskId>) (pending: TaskId list) =
            match pending with
            | [] -> seen
            | d :: rest when seen.Contains d -> go seen rest
            | d :: rest -> go (seen.Add d) ((match Map.tryFind d byId with | Some t -> t.DependsOn | None -> []) @ rest)
        go Set.empty task.DependsOn

    let private writes (file: string) (t: PlannedTask) = t.Writes |> List.exists (fun w -> PathPattern.matches w file)

    /// A file no task may write (outside every code area, or protected) cannot get a task: a popup kept where it was built.
    /// Such a file is left out here, or every plan would be refused.
    let writable (handover: Handover) (file: string) =
        match PathPattern.create file with
        | Error _ -> false
        | Ok p ->
            handover.Elements |> List.exists (fun e -> e.InScope && e.CodeAreas |> List.exists (fun ca -> PathPattern.isWithin p ca))
            && not (handover.ProtectedPaths |> List.exists (fun pp -> pp.Value <> PathPattern.machineGlob && PathPattern.mayOverlap pp p))
            && not (PathPattern.isMachineFile file)

    let check (handover: Handover) (popups: PopupFile list) (plan: Plan) : Finding list =
        let todo = popups |> List.filter (fun p -> writable handover p.File)
        if todo.IsEmpty then []
        else
            let byId = plan.Tasks |> List.map (fun t -> t.Id, t) |> Map.ofList
            let repoOf (t: PlannedTask) =
                t.Elements |> List.choose (fun e -> handover.Elements |> List.tryFind (fun x -> x.Id = e) |> Option.bind (fun x -> x.Repo)) |> List.tryHead
            // A task answers for a file in its own repo only (a split run's tasks are single-repo).
            let writers (p: PopupFile) =
                plan.Tasks |> List.filter (fun t -> writes p.File t && (p.Repo.IsNone || (repoOf t).IsNone || repoOf t = p.Repo))
            [ for p in todo do
                  let ws = writers p
                  if ws.Length <> 1 then Finding.Writers(p.File, p.Popups, ws |> List.map (fun t -> t.Id))
              for t in plan.Tasks do
                  let mine = todo |> List.filter (fun p -> writers p |> List.exists (fun w -> w.Id = t.Id))
                  let olds = mine |> List.choose (fun p -> p.MovedFrom)
                  // A host the popup's task writes only to remove the moved popup from it is not a second job.
                  let hosts = mine |> List.collect (fun p -> p.Hosts) |> List.distinct |> List.filter (fun h -> writes h t && not (List.contains h olds))
                  if mine.Length > 1 || not hosts.IsEmpty then
                      Finding.SharedTask(t.Id, (mine |> List.map (fun p -> p.File)) @ hosts)
              for p in todo do
                  match p.MovedFrom with
                  | Some old when not (List.contains old p.Hosts) && writable handover old ->
                      let ws = writers p
                      if not ws.IsEmpty && not (ws |> List.exists (writes old)) then
                          Finding.OldFileNotWritten(p.File, old, ws |> List.map (fun t -> t.Id))
                  | _ -> ()
              for p in todo do
                  let popupTasks = writers p
                  if not popupTasks.IsEmpty then
                      for host in p.Hosts do
                          for pt in plan.Tasks |> List.filter (writes host) do
                              if not (popupTasks |> List.exists (fun w -> w.Id = pt.Id || (ancestors byId pt).Contains w.Id)) then
                                  Finding.PageBeforePopup(host, pt.Id, popupTasks |> List.map (fun t -> t.Id), p.File, p.Popups) ]
            |> List.distinct

    let private names (xs: string list) = System.String.Join(", ", xs |> List.map (fun x -> $"'{x}'"))
    let private ids (ts: TaskId list) = System.String.Join(", ", ts |> List.map (fun t -> t.Value))

    let describe =
        function
        | Finding.Writers(f, ps, []) ->
            $"The popup file '{f}' (popups {names ps}) has to be built and no task writes it. Add one task that writes exactly '{f}' (helpers beside it, such as a stem glob, are fine) and builds those popups; the page task must depend on it."
        | Finding.Writers(f, ps, ts) ->
            $"The popup file '{f}' (popups {names ps}) is written by more than one task ({ids ts}). Keep one task per popup file: name the path exactly in that task only, and narrow any glob in the others so it does not cover '{f}'."
        | Finding.SharedTask(t, fs) ->
            $"Task {t.Value} writes more than one file that needs its own task ({names fs}). A popup file is built by its own task, apart from other popup files and from the page that hosts it: split it, and make the page task depend on the popup tasks. Name each popup file exactly so a glob does not cover the others."
        | Finding.OldFileNotWritten(f, old, ts) ->
            $"The popup file '{f}' takes a popup out of '{old}', and task {ids ts} does not write '{old}', so it cannot remove the popup there. Add the exact path '{old}' to that task's writes."
        | Finding.PageBeforePopup(page, pt, ts, f, ps) ->
            $"Task {pt.Value} writes the page '{page}', which hosts the popups {names ps} built in '{f}' by task {ids ts}, but does not depend on it. Add the dependency (directly or through other tasks) so the page runs after the popup."
