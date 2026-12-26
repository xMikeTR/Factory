namespace Factory.Core

open System
open System.Collections.Generic

/// Who answers for a page's placements. The single rule, computed from the plan alone, used by the placement gate, the task
/// briefs and the plan check, so they cannot disagree.
[<RequireQualifiedAccess>]
module PageWriters =
    /// Does this task write the page file?
    let writes (file: string) (t: PlannedTask) = t.Writes |> List.exists (fun w -> PathPattern.matches w file)

    /// The tasks that must have finished before `task` (its DependsOn, and theirs, and so on). Safe on a cycle.
    let private ancestors (byId: Map<TaskId, PlannedTask>) (task: PlannedTask) : Set<TaskId> =
        let rec go (seen: Set<TaskId>) (pending: TaskId list) =
            match pending with
            | [] -> seen
            | d :: rest when seen.Contains d -> go seen rest
            | d :: rest -> go (seen.Add d) ((match Map.tryFind d byId with | Some t -> t.DependsOn | None -> []) @ rest)
        go Set.empty task.DependsOn

    /// The tasks that write the page file and that no other page writer depends on (directly or through others): the last
    /// writers. They alone are held to the page's placements; a task that only builds data or components the page uses, or an
    /// earlier writer, is not. Independent writers all answer (the dispatcher runs them in one team, in order).
    let answerers (plan: PlannedTask list) (file: string) : TaskId list =
        let byId = plan |> List.map (fun t -> t.Id, t) |> Map.ofList
        let writers = plan |> List.filter (writes file)
        writers
        |> List.filter (fun t -> not (writers |> List.exists (fun o -> o.Id <> t.Id && (ancestors byId o).Contains t.Id)))
        |> List.map (fun t -> t.Id)

type PlanError =
    | EmptyPlan
    | HandoverMismatch of expected: string * actual: string
    | DuplicateTaskId of TaskId
    | NoWrites of TaskId
    | NoElements of TaskId
    | NoAutomatedVerify of TaskId
    | UnknownElement of TaskId * ElementId
    | OutOfScopeElement of TaskId * ElementId
    | UnknownDependency of TaskId * TaskId
    | DependencyCycle of TaskId list
    | WriteOutsideElement of TaskId * PathPattern
    /// A write outside the areas, where a linked element has no code area at all: narrowing the path cannot help.
    | WriteElementWithoutCode of TaskId * PathPattern * ElementId list
    | ProtectedWrite of TaskId * PathPattern
    | UnknownDecision of TaskId * DecisionId
    | CoverWithoutBinding of TaskId * DecisionId
    | UncoveredDecision of DecisionId
    | SelfSeededWithoutCleanup of TaskId * verify: string
    | EmptyVerify of TaskId * verify: string
    | InvalidTimeout of TaskId * verify: string
    | TestWritesOverlapWrites of TaskId * PathPattern * PathPattern
    | TestWriteOutsideElement of TaskId * PathPattern
    /// A task's elements live in more than one repo. A task is single-repo; split it.
    | MixedRepoTask of TaskId * repos: string list
    /// An element's repo is not one the run was given (--repo Name=path).
    | UnknownRepo of TaskId * repo: string
    /// Tasks on a dependency cycle that the dispatcher would have to merge into one team, and that team would span repos. Split the cycle.
    | CrossRepoCycle of TaskId list * repos: string list
    /// An invariant must run something the Implementer cannot edit: a path under TestWrites or a protected path.
    | InvariantNotUnderTestWrites of TaskId * verifyName: string
    /// `pobserve-check` takes exactly <specs-dir> <SpecName> <log file|dir>; anything else exits 1.
    | PObserveCheckArity of TaskId * verifyName: string
    /// `! pobserve-check` passes on any failure (compile error, parse error, bad call), not only a violation.
    | NegatedPObserveCheck of TaskId * verifyName: string
    /// A change handover has units, and none of them touches, names or scopes any element of this task.
    | NoUnit of TaskId
    /// A bound page has approved placements that are not in the repo today, and no task writes the page file: nothing could add them.
    | PageNotWritten of file: string * placements: string list
    /// A popup file that has to be built is not written by exactly one task, shares its task, or its page does not wait for it.
    | PopupPlan of PopupTasks.Finding
    /// A task writes one exact file that is at or near the file-size limit and no write path covers a sibling file beside it, so a
    /// split (the only way to stay under the limit) would be refused. Widen the writes to a folder or stem glob inside the code area.
    | SplitHasNowhereToGo of TaskId * file: string * lines: int * limit: int

[<RequireQualifiedAccess>]
module PlanError =
    /// Plain-language reasons, written to be fed straight back to the planner agent.
    let describe =
        function
        | EmptyPlan -> "The plan has no tasks."
        | HandoverMismatch(e, a) -> $"The plan targets handover '{a}' but the package is '{e}'. Plan against the package you were given."
        | DuplicateTaskId t -> $"Task id {t.Value} is used more than once."
        | NoWrites t -> $"Task {t.Value} declares no `writes` paths."
        | NoElements t -> $"Task {t.Value} is not linked to any C4 element."
        | NoAutomatedVerify t -> $"Task {t.Value} has no automated verify entry; manual checks alone cannot pass a task."
        | UnknownElement(t, e) -> $"Task {t.Value} references element '{e.Value}', which is not in the handover package. If the element is in the design, it has no code area (own or inherited), so it can't be planned; give it or its container d.code in designc."
        | OutOfScopeElement(t, e) -> $"Task {t.Value} references element '{e.Value}', which is context only in this work item. Link only the elements in scope."
        | PageNotWritten(f, ps) ->
            let names = String.Join(", ", ps)
            $"The page '{f}' has approved placements that are not in the repo yet ({names}), and no task writes it. Add a task that writes '{f}' and builds every one of them; tasks that only build data or components the page uses do not deliver the page. That task must depend on those tasks so it runs last."
        | PopupPlan f -> PopupTasks.describe f
        | SplitHasNowhereToGo(t, f, n, limit) ->
            $"Task {t.Value} writes '{f}' ({n} lines, limit {limit}) as one exact path, and none of its write paths covers a new file beside it. The file may not grow past the limit, so the task has to put new code in a new file: make the path a folder or stem glob inside the same code area (for example 'folder/**' or 'folder/Stem*.ext'), or add the sibling file's path."
        | NoUnit t -> $"Task {t.Value} belongs to no unit of this change: none of the units touches, names or has in scope any of its elements. Link the task to the elements of one unit."
        | UnknownDependency(t, d) -> $"Task {t.Value} depends on {d.Value}, which does not exist."
        | DependencyCycle ids -> "Tasks depend on each other in a cycle: " + String.Join(" -> ", ids |> List.map (fun (TaskId v) -> v))
        | WriteOutsideElement(t, p) -> $"Task {t.Value} writes '{p.Value}', which is outside the code areas of its elements. Link the right element or narrow the path."
        | WriteElementWithoutCode(t, p, es) ->
            let names = String.Join(", ", es |> List.map (fun e -> $"'{e.Value}'"))
            $"Task {t.Value} writes '{p.Value}', but its element {names} has no code area (own or inherited from its container), so no path is inside it. Narrowing the path cannot fix this; give the element or its container d.code in designc."
        | ProtectedWrite(t, p) -> $"Task {t.Value} writes '{p.Value}', which overlaps a protected path. Tasks may not change the registry, CI, verify scripts, or a generated machine file (`*.machine.g.ts`)."
        | UnknownDecision(t, d) -> $"Task {t.Value} covers decision {d.Value}, which is not bound in this package."
        | CoverWithoutBinding(t, d) -> $"Task {t.Value} covers {d.Value} but touches none of the elements that decision binds."
        | UncoveredDecision d -> $"No task covers bound decision {d.Value}. Every bound decision needs at least one task whose verify proves it."
        | SelfSeededWithoutCleanup(t, v) -> $"Task {t.Value}, verify '{v}': self-seeded checks must declare a cleanup."
        | EmptyVerify(t, v) -> $"Task {t.Value}, verify '{v}' has no command or instructions."
        | InvalidTimeout(t, v) -> $"Task {t.Value}, verify '{v}' needs a positive timeoutSeconds."
        | TestWritesOverlapWrites(t, w, tw) -> $"Task {t.Value}: `writes` '{w.Value}' overlaps `testWrites` '{tw.Value}'. Production and test paths must be disjoint: the TestAuthor and the Implementer never edit the same files."
        | MixedRepoTask(t, rs) -> $"Task {t.Value} links elements from more than one repo (" + String.Join(", ", rs) + "). A task works in one repo: split it into one task per repo."
        | CrossRepoCycle(ids, rs) -> "Tasks " + String.Join(", ", ids |> List.map (fun (TaskId v) -> v)) + " depend on each other across repos (" + String.Join(", ", rs) + ") and overlap in their writes, so they cannot be built apart. Remove the dependency that goes back across the repos, or make the writes disjoint."
        | UnknownRepo(t, r) -> $"Task {t.Value} links an element in repo '{r}', which this run was not given."
        | TestWriteOutsideElement(t, p) -> $"Task {t.Value} has testWrites '{p.Value}', which is outside the code areas of its elements."
        | InvariantNotUnderTestWrites(t, v) -> $"Task {t.Value}, invariant '{v}' runs nothing under the task's testWrites or a protected path, so the Implementer could weaken it. Point its command at the tests it checks."
        | PObserveCheckArity(t, v) -> $"Task {t.Value}, verify '{v}' calls pobserve-check with the wrong number of arguments. It takes exactly three: pobserve-check [--expect-violation] <specs-dir> <SpecName> <log file|dir>, with the logs produced earlier in the same command."
        | NegatedPObserveCheck(t, v) -> $"Task {t.Value}, verify '{v}' negates pobserve-check with '!', which also passes when the spec fails to compile or a log line is garbled. To prove the spec rejects a log, run pobserve-check --expect-violation <specs-dir> <SpecName> <log>: it exits 0 only on a spec violation."

/// A plan that has passed every rule against a specific handover. The only way to get one is
/// PlanValidator.validate, so anything that takes a ValidatedPlan (the dispatcher, the runner)
/// cannot be handed an unchecked plan.
[<Sealed; AllowNullLiteral>]
type ValidatedPlan internal (plan: Plan, handover: Handover) =
    member _.Plan = plan
    member _.Handover = handover
    /// The repo a task works in: derived, never planned. The single repo of its elements; None when the design declares no repos.
    /// A function and not a field on PlannedTask, because the planner writes PlannedTask and a repo it could set would be
    /// one more thing to validate; here a plan that passed validation can only have zero or one repo per task.
    member _.RepoOf(id: TaskId) : string option =
        plan.Tasks
        |> List.tryFind (fun t -> t.Id = id)
        |> Option.bind (fun t ->
            handover.Elements
            |> List.filter (fun e -> List.contains e.Id t.Elements)
            |> List.choose (fun e -> e.Repo)
            |> List.distinct
            |> function [ r ] -> Some r | _ -> None)

/// Task grouping shared by the validator and the dispatcher, so both apply the same overlap rule.
[<RequireQualifiedAccess>]
module internal TaskGraph =
    /// Everything a task may write, production and test paths alike.
    let footprint (t: PlannedTask) = t.Writes @ t.TestWrites

    /// Two tasks in different repos never overlap: the same glob names two different directories.
    let tasksOverlap (repoOf: TaskId -> string option) (a: PlannedTask) (b: PlannedTask) =
        match repoOf a.Id, repoOf b.Id with
        | Some ra, Some rb when ra <> rb -> false
        | _ -> footprint a |> List.exists (fun wa -> footprint b |> List.exists (PathPattern.mayOverlap wa))

    /// Tarjan's strongly connected components over nodes 0..n-1.
    let scc (n: int) (succ: int -> int seq) : int list list =
        let index = Array.create n -1
        let low = Array.zeroCreate n
        let onStack = Array.zeroCreate n
        let stack = Stack<int>()
        let mutable next = 0
        let result = ResizeArray<int list>()

        let rec strong v =
            index.[v] <- next
            low.[v] <- next
            next <- next + 1
            stack.Push v
            onStack.[v] <- true

            for w in succ v do
                if index.[w] = -1 then
                    strong w
                    low.[v] <- min low.[v] low.[w]
                elif onStack.[w] then
                    low.[v] <- min low.[v] index.[w]

            if low.[v] = index.[v] then
                let mutable comp = []
                let mutable fin = false
                while not fin do
                    let w = stack.Pop()
                    onStack.[w] <- false
                    comp <- w :: comp
                    fin <- (w = v)
                result.Add comp

        for v in 0 .. n - 1 do
            if index.[v] = -1 then strong v

        List.ofSeq result

[<RequireQualifiedAccess>]
module PlanValidator =

    let private isBlank (s: string) = String.IsNullOrWhiteSpace s

    /// Does the command mention a path under one of `areas`? Tokens are split on shell
    /// punctuation; a token counts when it, or something inside it, matches an area.
    let private mentionsPathUnder (areas: PathPattern list) (run: string) =
        run.Split([| ' '; '\t'; ';'; '&'; '|'; '('; ')'; '"'; '\''; '<'; '>' |], StringSplitOptions.RemoveEmptyEntries)
        |> Array.choose (fun tok -> match PathPattern.create tok with Ok p -> Some p.Value | Error _ -> None)
        |> Array.exists (fun tok -> areas |> List.exists (fun a -> PathPattern.matches a tok || PathPattern.matches a (tok + "/_")))

    /// Shell words of a command, bookings kept inside a word; `;`, `&`, `|`, `(`, `)` and newlines
    /// end a command and come out as the word "|".
    let private shellWords (run: string) =
        let words = ResizeArray<string>()
        let word = Text.StringBuilder()
        let flush () = if word.Length > 0 then words.Add(word.ToString()); word.Clear() |> ignore
        let mutable booking = None
        for c in run do
            match booking, c with
            | Some q, _ when c = q -> booking <- None; word.Append c |> ignore
            | Some _, _ -> word.Append c |> ignore
            | None, ('"' | '\'') -> booking <- Some c; word.Append c |> ignore
            | None, (' ' | '\t') -> flush ()
            | None, (';' | '&' | '|' | '(' | ')' | '\n') -> flush (); words.Add "|"
            | None, _ -> word.Append c |> ignore
        flush ()
        List.ofSeq words

    /// Does every `pobserve-check` call in the command pass exactly three arguments (after an optional --expect-violation)?
    let private pobserveCheckArityOk (run: string) =
        let rec go words =
            match words with
            | [] -> true
            | "pobserve-check" :: rest ->
                let args = rest |> List.takeWhile ((<>) "|")
                let positional = match args with "--expect-violation" :: a -> a | a -> a
                positional.Length = 3 && go (List.skip args.Length rest)
            | _ :: rest -> go rest
        go (shellWords run)

    /// Is any `pobserve-check` call negated with `!`?
    let private pobserveCheckNegated (run: string) =
        shellWords run |> List.pairwise |> List.exists (fun (a, b) -> a = "!" && b = "pobserve-check")

    /// First dependency cycle found, as the list of task ids around it (first id repeated at the end).
    ///
    /// Spec: "validator: dependency cycle and unknown dep".
    /// Depth-first search with three colours: unvisited, on-the-stack, finished. Reaching a node
    /// that is on the stack means a cycle; the cycle is the stack from that node to here.
    /// Ignore dependencies on unknown ids (validate reports those separately).
    let findCycle (tasks: PlannedTask list) : TaskId list option =
        let deps = tasks |> List.fold (fun m t -> Map.add t.Id t.DependsOn m) Map.empty
        let onStack, finished = HashSet<TaskId>(), HashSet<TaskId>()
        // `path` is the DFS stack, most recent first.
        let rec visit (path: TaskId list) (id: TaskId) : TaskId list option =
            if finished.Contains id then None
            elif onStack.Contains id then
                let fromHere = List.rev path |> List.skipWhile ((<>) id)
                Some(fromHere @ [ id ])
            else
                onStack.Add id |> ignore
                let found = deps[id] |> List.filter deps.ContainsKey |> List.tryPick (visit (id :: path))
                onStack.Remove id |> ignore
                finished.Add id |> ignore
                found
        tasks |> List.tryPick (fun t -> visit [] t.Id)

    /// Spec: every test starting "validator:".
    /// Collect ALL errors (don't stop at the first): the list goes back to the planner in one go.
    /// One PlanError case = one rule. Suggested order:
    ///   plan-level:  EmptyPlan, HandoverMismatch (id AND digest), DuplicateTaskId
    ///   per task:    NoWrites, NoElements, NoAutomatedVerify, UnknownElement,
    ///                ProtectedWrite (mayOverlap with any protected path) else
    ///                WriteOutsideElement (not isWithin any code area of the task's elements),
    ///                the same for TestWrites (TestWriteOutsideElement), TestWritesOverlapWrites,
    ///                UnknownDependency, UnknownDecision, CoverWithoutBinding,
    ///                verify entries: EmptyVerify, SelfSeededWithoutCleanup, InvalidTimeout,
    ///                InvariantNotUnderTestWrites, PObserveCheckArity, NegatedPObserveCheck
    ///   whole plan:  UncoveredDecision (every handover decision covered by some task), DependencyCycle
    /// Return Ok(ValidatedPlan(plan, handover)) only when the list is empty. The constructor is
    /// `internal`: this function is the only door into ValidatedPlan.
    let private planLevel (handover: Handover) (plan: Plan) =
        [ if plan.Tasks.IsEmpty then EmptyPlan
          if plan.HandoverId <> handover.Id then HandoverMismatch(handover.Id, plan.HandoverId)
          if plan.HandoverDigest <> handover.Digest then HandoverMismatch(handover.Digest, plan.HandoverDigest)
          for id, n in plan.Tasks |> List.countBy (fun t -> t.Id) do
              if n > 1 then DuplicateTaskId id ]

    let private verifyErrors (handover: Handover) (t: PlannedTask) (v: VerifyEntry) =
        [ match v with
          | Automated a ->
              if isBlank a.Run then EmptyVerify(t.Id, a.Name)
              if a.Kind = SelfSeeded && (a.Cleanup |> Option.forall isBlank) then SelfSeededWithoutCleanup(t.Id, a.Name)
              if a.TimeoutSeconds <= 0 then InvalidTimeout(t.Id, a.Name)
              if a.Kind = Invariant && not (isBlank a.Run) && not (mentionsPathUnder (t.TestWrites @ handover.ProtectedPaths) a.Run) then
                  InvariantNotUnderTestWrites(t.Id, a.Name)
              if not (pobserveCheckArityOk a.Run) then PObserveCheckArity(t.Id, a.Name)
              if pobserveCheckNegated a.Run then NegatedPObserveCheck(t.Id, a.Name)
          | Manual m -> if isBlank m.Instructions then EmptyVerify(t.Id, m.Name) ]

    let private taskLevel (knownRepos: string list) (handover: Handover) (elements: Map<_, _>) (decisions: Map<_, _>) (taskIds: Set<_>) (t: PlannedTask) =
        let known = t.Elements |> List.choose (fun e -> Map.tryFind e elements)
        let repos = known |> List.choose (fun (e: ElementSpec) -> e.Repo) |> List.distinct |> List.sort
        // An out-of-scope element is rejected at the link (OutOfScopeElement), so its code areas
        // count here and a write into them is not reported a second time.
        let codeAreas = known |> List.collect (fun e -> e.CodeAreas)
        let bare = known |> List.filter (fun e -> e.CodeAreas.IsEmpty) |> List.map (fun e -> e.Id)
        let writeOutside w = if bare.IsEmpty then WriteOutsideElement(t.Id, w) else WriteElementWithoutCode(t.Id, w, bare)
        [ if repos.Length > 1 then MixedRepoTask(t.Id, repos)
          if not knownRepos.IsEmpty then
              for r in repos do
                  if not (List.contains r knownRepos) then UnknownRepo(t.Id, r)
          if t.Writes.IsEmpty then NoWrites t.Id
          if t.Elements.IsEmpty then NoElements t.Id
          if not (t.Verify |> List.exists (function Automated _ -> true | Manual _ -> false)) then NoAutomatedVerify t.Id
          for e in t.Elements do
              match Map.tryFind e elements with
              | None -> UnknownElement(t.Id, e)
              | Some el -> if not el.InScope then OutOfScopeElement(t.Id, e)
          // The generated machine glob matches a file in any folder, so it would overlap every write glob: a write is refused when it names such a file.
          let overlapsProtected (w: PathPattern) =
              PathPattern.isMachineFile w.Value
              || handover.ProtectedPaths |> List.exists (fun p -> p.Value <> PathPattern.machineGlob && PathPattern.mayOverlap p w)
          for w in t.Writes do
              if overlapsProtected w then ProtectedWrite(t.Id, w)
              elif not (codeAreas |> List.exists (PathPattern.isWithin w)) then writeOutside w
          for tw in t.TestWrites do
              if overlapsProtected tw then ProtectedWrite(t.Id, tw)
              elif not (codeAreas |> List.exists (PathPattern.isWithin tw)) then TestWriteOutsideElement(t.Id, tw)
              for w in t.Writes do
                  if PathPattern.mayOverlap w tw then TestWritesOverlapWrites(t.Id, w, tw)
          for d in t.DependsOn do
              if not (taskIds.Contains d) then UnknownDependency(t.Id, d)
          for c in t.Covers do
              match Map.tryFind c decisions with
              | None -> UnknownDecision(t.Id, c)
              | Some d -> if not (d.Binds |> List.exists (fun b -> List.contains b t.Elements)) then CoverWithoutBinding(t.Id, c)
          yield! t.Verify |> List.collect (verifyErrors handover t) ]

    /// The dispatcher merges tasks that overlap, or that depend on each other in a cycle, into one team, and a team never spans
    /// repos. Find that merge here, so it is a plan error the planner can fix and not a dispatch-time failure.
    let private crossRepoCycle (handover: Handover) (plan: Plan) =
        let tasks = Array.ofList plan.Tasks
        let repoOf (t: PlannedTask) =
            handover.Elements |> List.filter (fun e -> List.contains e.Id t.Elements) |> List.choose (fun e -> e.Repo) |> List.distinct
            |> function [ r ] -> Some r | _ -> None
        let repos = tasks |> Array.map repoOf
        let repoById = tasks |> Seq.mapi (fun i t -> t.Id, repos.[i]) |> Seq.distinctBy fst |> dict
        let succ i =
            seq {
                for j in 0 .. tasks.Length - 1 do
                    if j <> i && (List.contains tasks.[i].Id tasks.[j].DependsOn || TaskGraph.tasksOverlap (fun id -> repoById.[id]) tasks.[i] tasks.[j]) then j
            }
        TaskGraph.scc tasks.Length succ
        |> List.tryPick (fun comp ->
            let inComp = comp |> List.choose (fun i -> repos.[i]) |> List.distinct |> List.sort
            if comp.Length > 1 && inComp.Length > 1 then Some(CrossRepoCycle(comp |> List.map (fun i -> tasks.[i].Id), inComp)) else None)

    let private wholePlan (handover: Handover) (plan: Plan) =
        [ for d in handover.Decisions do
              if not (plan.Tasks |> List.exists (fun t -> List.contains d.Id t.Covers)) then UncoveredDecision d.Id
          match findCycle plan.Tasks with
          | Some cycle -> DependencyCycle cycle
          | None -> ()
          match crossRepoCycle handover plan with
          | Some e -> e
          | None -> () ]

    let private pageErrors (pagesMissing: (string * string list) list) (plan: Plan) =
        [ for file, ids in pagesMissing do
              if not ids.IsEmpty && PageWriters.answerers plan.Tasks file |> List.isEmpty then PageNotWritten(file, ids) ]

    /// A task's exact-path file that is at or near the file-size limit, with no write path of the same kind (writes or testWrites)
    /// that covers a sibling beside it. `sizes` is (path, lines) of existing files near or over the limit; empty or limit 0 is off.
    /// Each finding is (task, file, lines, roomToWiden): roomToWiden is true when some code area of the task's elements covers a sibling,
    /// so the planner can fix it; false when the design's code area is itself too narrow, where no plan could (see splitErrors).
    let private splitFindings (sizes: (string * int) list) (limit: int) (handover: Handover) (plan: Plan) =
        let sizeOf = dict (sizes |> List.map (fun (p, n) -> p.Replace('\\', '/'), n))
        let elements = handover.Elements |> List.map (fun e -> e.Id, e) |> Map.ofList
        [ if limit > 0 && not sizes.IsEmpty then
              for t in plan.Tasks do
                  let codeAreas = t.Elements |> List.choose (fun e -> Map.tryFind e elements) |> List.collect (fun e -> e.CodeAreas)
                  for group in [ t.Writes; t.TestWrites ] do
                      for w in group do
                          let key = w.Value.Replace('\\', '/')
                          if PathPattern.isExact w && sizeOf.ContainsKey key && sizeOf[key] * 10 >= limit * 9 then
                              let probes = FileSize.siblingProbes w.Value
                              if not (group |> List.exists (fun g -> probes |> List.exists (PathPattern.matches g))) then
                                  t.Id, w.Value, sizeOf[key], codeAreas |> List.exists (fun ca -> probes |> List.exists (PathPattern.matches ca)) ]

    /// Refused: the planner can widen the write path, because a code area of the task's elements covers a sibling.
    let private splitErrors sizes limit handover plan =
        [ for t, f, n, room in splitFindings sizes limit handover plan do
              if room then SplitHasNowhereToGo(t, f, n, limit) ]

    /// Not refused, but worth telling: (task, file) where the design's code area leaves no room for a sibling either, so asking the planner
    /// would waste attempts. The task brief names the file as near the limit and tells the agent to raise a decision.
    let splitWarnings (sizes: (string * int) list) (limit: int) (handover: Handover) (plan: Plan) : (TaskId * string) list =
        [ for t, f, _, room in splitFindings sizes limit handover plan do
              if not room then t, f ]

    /// `knownRepos` is the repo names the run was given (--repo Name=path). Empty means "not checked": a single-repo run.
    /// `pagesMissing` is (page file, approved placement ids that are not in the repo today) for each bound page: the caller reads
    /// the repo, this stays pure. A page with missing placements must be written by at least one task.
    /// `popups` are the popup files the run decided that have to be built (see PopupTasks); empty leaves that rule off.
    let validateWithPopups (knownRepos: string list) (pagesMissing: (string * string list) list) (popups: PopupFile list) (sizes: (string * int) list) (limit: int) (handover: Handover) (plan: Plan) : Result<ValidatedPlan, PlanError list> =
        match Units.apply handover plan with
        | Error unclaimed -> Error(unclaimed |> List.map NoUnit)
        | Ok plan ->
            let elements = handover.Elements |> List.map (fun e -> e.Id, e) |> Map.ofList
            let decisions = handover.Decisions |> List.map (fun d -> d.Id, d) |> Map.ofList
            let taskIds = plan.Tasks |> List.map (fun t -> t.Id) |> Set.ofList

            match planLevel handover plan @ (plan.Tasks |> List.collect (taskLevel knownRepos handover elements decisions taskIds)) @ wholePlan handover plan @ pageErrors pagesMissing plan @ (PopupTasks.check handover popups plan |> List.map PopupPlan) @ splitErrors sizes limit handover plan with
            | [] -> Ok(ValidatedPlan(plan, handover))
            | errors -> Error errors

    let validateWithFiles (knownRepos: string list) (pagesMissing: (string * string list) list) (sizes: (string * int) list) (limit: int) (handover: Handover) (plan: Plan) : Result<ValidatedPlan, PlanError list> =
        validateWithPopups knownRepos pagesMissing [] sizes limit handover plan

    let validateWithPages (knownRepos: string list) (pagesMissing: (string * string list) list) (handover: Handover) (plan: Plan) : Result<ValidatedPlan, PlanError list> =
        validateWithFiles knownRepos pagesMissing [] 0 handover plan

    let validateWithRepos (knownRepos: string list) (handover: Handover) (plan: Plan) : Result<ValidatedPlan, PlanError list> =
        validateWithPages knownRepos [] handover plan

    let validate (handover: Handover) (plan: Plan) : Result<ValidatedPlan, PlanError list> = validateWithRepos [] handover plan
