namespace Factory.Core

open System
open System.Text.Json
open System.Text.RegularExpressions

/// One thing a user does to a control: the verb (`click`, `fill`, `select`), its role and its accessible name.
type RouteAct = string * string * string

/// What route choice knows about a screen: which states wait on a request, which are unsaved or failed (from the spec), and the steps of each
/// approved scenario of the screen and the overlays it hosts (read from designc's generated scenario test, which is all the handover carries of them).
/// `Writes` is true when those scenarios declare a write operation: only then does the Factory have a reason to think a write carries data.
type RouteCtx =
    { Writes: bool
      Pending: Set<string>
      Unsaved: Set<string>
      Failed: Set<string>
      Scenarios: (string * RouteAct list) list
      /// The option a scenario chooses at a select (first example), by act: carried onto an act the route takes from that scenario.
      Values: Map<RouteAct, string> }

/// A control that stages a write but supplies nothing to write (no field filled or chosen before it, no approved scenario of the screen clicks it).
/// `Faults` are the failing-write states whose first route goes through it, `Paths` the 1-based path numbers that commit through it, and
/// `Alternative` the control of another route that does supply data (None when there is none).
type RouteFinding =
    { Role: string
      Name: string
      State: string
      Faults: string list
      Paths: int list
      Alternative: string option }

/// How a generated test reaches a state through a write. A route that stages a write through a control with no data (a menu item that only says
/// "stage") cannot make an honest page send anything, so where the handover has another route that supplies data (an approved scenario's control, or
/// a fill/select before the staging click) the test takes that one. Same handover, same routes: every choice is by order in the handover.
[<RequireQualifiedAccess>]
module UiRoutes =
    let empty : RouteCtx = { Writes = false; Pending = Set.empty; Unsaved = Set.empty; Failed = Set.empty; Scenarios = []; Values = Map.empty }

    let private statesWith (specJson: string) (keyIs: JsonElement -> bool) : Set<string> =
        try
            use d = JsonDocument.Parse specJson
            match d.RootElement.TryGetProperty "states" with
            | true, sts when sts.ValueKind = JsonValueKind.Object ->
                [ for st in sts.EnumerateObject() do if st.Value.ValueKind = JsonValueKind.Object && keyIs st.Value then yield st.Name ] |> Set.ofList
            | _ -> Set.empty
        with :? JsonException -> Set.empty

    let private nonEmpty (key: string) (st: JsonElement) =
        match st.TryGetProperty key with
        | true, a -> a.ValueKind = JsonValueKind.Array && a.GetArrayLength() > 0
        | _ -> false

    let private actRx = Regex("""page\.getByRole\("([^"]+)",\s*\{\s*name:\s*("(?:[^"\\]|\\.)*")\s*\}\)\.(click|fill|selectOptions)\((?:("(?:[^"\\]|\\.)*"))?""")
    let private testRx = Regex("test\\(\"(.+?) example (\\d+)\"")

    /// The acts of each scenario in a generated scenario test, by scenario id (the first example's), in id order.
    let private scenarioActs (text: string) : (string * RouteAct list) list =
        let heads = testRx.Matches text |> Seq.cast<Match> |> Seq.toList
        [ for i, m in List.indexed heads do
              let stop = if i + 1 < heads.Length then heads[i + 1].Index else text.Length
              let block = text.Substring(m.Index, stop - m.Index)
              let acts =
                  [ for a in actRx.Matches block |> Seq.cast<Match> ->
                        let verb = match a.Groups[3].Value with | "selectOptions" -> "select" | v -> v
                        let name = try JsonSerializer.Deserialize<string>(a.Groups[2].Value) with :? JsonException -> a.Groups[2].Value
                        (verb, a.Groups[1].Value, name) ]
              yield m.Groups[1].Value, m.Groups[2].Value, acts ]
        |> List.groupBy (fun (id, _, _) -> id)
        |> List.map (fun (id, rows) -> id, (rows |> List.minBy (fun (_, n, _) -> int n) |> fun (_, _, acts) -> acts))

    /// The option each scenario select chooses, when it is a string literal (the first one seen for an act wins).
    let private scenarioValues (text: string) : (RouteAct * string) list =
        [ for a in actRx.Matches text |> Seq.cast<Match> do
              if a.Groups[3].Value = "selectOptions" && a.Groups[4].Success then
                  let name = try JsonSerializer.Deserialize<string>(a.Groups[2].Value) with :? JsonException -> a.Groups[2].Value
                  let v = try JsonSerializer.Deserialize<string>(a.Groups[4].Value) with :? JsonException -> a.Groups[4].Value
                  yield ("select", a.Groups[1].Value, name), v ]

    /// The route context of one screen: `specJson` is its spec, `tests` the handover's scenario tests, `names` the screen and the overlays it hosts.
    let ctxOf (specJson: string) (tests: ScenarioScreen list) (names: string list) : RouteCtx =
        let mine = tests |> List.filter (fun t -> List.contains t.Screen names)
        { Writes = mine |> List.exists (fun t -> t.Scenarios |> List.exists (fun s -> s.Operation |> Option.exists (fun (_, m, _) -> not (String.Equals(m, "GET", StringComparison.OrdinalIgnoreCase)))))
          Pending = statesWith specJson (nonEmpty "pending")
          Unsaved = statesWith specJson (fun st -> match st.TryGetProperty "unsaved" with | true, u -> u.ValueKind = JsonValueKind.True | _ -> false)
          Failed = statesWith specJson (nonEmpty "failed")
          Scenarios = mine |> List.collect (fun t -> scenarioActs t.Test.Text) |> List.sortBy fst
          Values = mine |> List.collect (fun t -> scenarioValues t.Test.Text) |> List.distinctBy fst |> Map.ofList }

    let private pageOf (state: string) = state.Split('|')[0]

    let private act (st: UiPathStep) : RouteAct option =
        try
            use d = JsonDocument.Parse st.On
            match d.RootElement.EnumerateObject() |> Seq.tryHead with
            | Some p when p.Name <> "event" && p.Value.ValueKind = JsonValueKind.Object ->
                Some(p.Name, p.Value.GetProperty("role").GetString(), p.Value.GetProperty("name").GetString())
            | _ -> None
        with
        | :? JsonException | :? System.Collections.Generic.KeyNotFoundException | :? InvalidOperationException -> None

    let private verbIs (v: string) (st: UiPathStep) = match act st with | Some(x, _, _) -> x = v | None -> false
    let private isClick = verbIs "click"
    let private isData (st: UiPathStep) = verbIs "fill" st || verbIs "select" st
    let private isCommit (ctx: RouteCtx) (st: UiPathStep) = isClick st && ctx.Pending.Contains(pageOf st.To)
    let private clean (ctx: RouteCtx) (state: string) =
        let p = pageOf state
        not (ctx.Pending.Contains p || ctx.Unsaved.Contains p || ctx.Failed.Contains p)

    let private firstCommit ctx (steps: UiPathStep list) = steps |> List.tryFindIndex (isCommit ctx)

    type private Eval = { HasData: bool; Proven: bool; Direct: bool; Control: UiPathStep option; ControlIdx: int; Start: int }
    let private supplies (e: Eval) = e.Direct || e.HasData || e.Proven
    let private rank (e: Eval) = if e.HasData && e.Proven then 0 elif e.Proven then 1 else 2

    /// What the steps before the commit at index `c` supply. The staging segment starts after the last arrival at a clean page state (not by a
    /// fill or select, which stay where they are); a fill or select in it is data, and so is a control an approved scenario clicks. A commit with no
    /// staging click before it is the write itself (one click), not a control that stages something, so it is left as it is.
    let private evalAt (ctx: RouteCtx) (steps: UiPathStep list) (c: int) : Eval =
        let before = List.take c steps
        let start = before |> List.fold (fun (i, s) st -> i + 1, (if not (isData st) && clean ctx st.To then i + 1 else s)) (0, 0) |> snd
        let seg = before |> List.indexed |> List.skip start
        let control = seg |> List.filter (fun (_, st) -> isClick st) |> List.tryLast
        let proven = control |> Option.bind (fun (_, st) -> act st) |> Option.exists (fun a -> ctx.Scenarios |> List.exists (fun (_, acts) -> List.contains a acts))
        { HasData = seg |> List.exists (fun (_, st) -> isData st)
          Proven = proven
          Direct = control.IsNone
          Control = control |> Option.map snd
          ControlIdx = control |> Option.map fst |> Option.defaultValue -1
          Start = start }

    let private onText (ctx: RouteCtx) (verb: string, role: string, name: string) =
        let fields = [ "role", role; "name", name ] @ (match ctx.Values.TryFind((verb, role, name)) with | Some v -> [ "value", v ] | None -> [])
        JsonSerializer.Serialize(dict [ verb, box (dict fields) ], JsonSerializerOptions(Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping))

    /// Every click in the route that an approved scenario also makes (a control that stages or applies something), with the fills and selects that
    /// scenario does before it, when the route's own staging segment lacks them: the page may not act on the click without them (an Apply that ignores
    /// an empty required field leaves its popup open, and the next step then has nothing to act on). The scenario's value rides on a select it
    /// inserts. Acts already in the segment are not repeated; a click that commits (arrives at a page waiting on a request) is left as it is.
    let private complete (ctx: RouteCtx) (steps: UiPathStep list) : UiPathStep list =
        // A form starts empty each time its popup opens, so what an earlier round filled does not count: the segment also restarts when a
        // step arrives with every overlay closed (a pair state `page|closed`).
        let closed (st: UiPathStep) = st.To.Contains "|" && st.To.EndsWith "|closed"
        let segStart (out: UiPathStep list) =
            out |> List.fold (fun (i, s) st -> i + 1, (if closed st || (not (isData st) && clean ctx st.To) then i + 1 else s)) (0, 0) |> snd
        let add (out: UiPathStep list) (st: UiPathStep) =
            match (if isClick st && not (isCommit ctx st) then act st else None) with
            | Some control ->
                match ctx.Scenarios |> List.tryFind (fun (_, acts) -> List.contains control acts) with
                | Some(id, acts) ->
                    let have = out |> List.skip (segStart out) |> List.choose act |> Set.ofList
                    let missing =
                        acts |> List.takeWhile (fun a -> a <> control) |> List.filter (fun (v, _, _) -> v = "fill" || v = "select")
                        |> List.filter (fun a -> not (have.Contains a)) |> List.distinct
                    out @ (missing |> List.map (fun a -> { From = st.From; Event = $"scenario {id}"; On = onText ctx a; To = st.From })) @ [ st ]
                | None -> out @ [ st ]
            | None -> out @ [ st ]
        steps |> List.fold add []

    /// A route that arrives at `state` without a write and supplies data to the commit step that leaves it: the best by (scenario proven and data,
    /// scenario proven, data), then the shortest, then the first in the handover.
    let private dataRoute (ctx: RouteCtx) (paths: UiPath list) (state: string) (commit: UiPathStep) : UiPathStep list option =
        [ for pi, p in List.indexed paths do
              for i, st in List.indexed p.Steps do
                  if st.To = state then
                      let prefix = List.take (i + 1) p.Steps
                      if (firstCommit ctx prefix).IsNone then
                          let e = evalAt ctx (prefix @ [ commit ]) prefix.Length
                          if supplies e && not e.Direct then yield (rank e, prefix.Length, pi), prefix ]
        |> List.sortBy fst
        |> List.tryHead
        |> Option.map snd

    /// `steps` (a route that arrives somewhere), changed only when its first commit stages through a control that supplies no data and another route
    /// supplies it: that route, then the rest from the commit on. Unchanged when the handover declares no write, or no other route has data.
    let improve (ctx: RouteCtx) (paths: UiPath list) (steps: UiPathStep list) : UiPathStep list =
        if not ctx.Writes then steps
        else
            complete ctx
                (match firstCommit ctx steps with
                 | None -> steps
                 | Some c when supplies (evalAt ctx steps c) -> steps
                 | Some c ->
                     match dataRoute ctx paths steps[c].From steps[c] with
                     | Some route -> route @ List.skip c steps
                     | None -> steps)

    /// The steps a path test walks for `p`: `improve`, except that a path with no route that supplies data stops before the commit, so it still proves
    /// the control is there and leads to the staging state without requiring a write the page cannot send. `findings` says what that leaves uncovered.
    let pathSteps (ctx: RouteCtx) (paths: UiPath list) (p: UiPath) : UiPathStep list =
        if not ctx.Writes then p.Steps
        else
            complete ctx
                (match firstCommit ctx p.Steps with
                 | None -> p.Steps
                 | Some c when supplies (evalAt ctx p.Steps c) -> p.Steps
                 | Some c ->
                     match dataRoute ctx paths p.Steps[c].From p.Steps[c] with
                     | Some route -> route @ List.skip c p.Steps
                     | None -> List.take c p.Steps)

    /// The paths with the steps their tests walk (`pathSteps`); targets, and so titles made from the originals, are kept by the caller.
    let routed (ctx: RouteCtx) (paths: UiPath list) : UiPath list =
        if not ctx.Writes then paths else paths |> List.map (fun p -> { p with Steps = pathSteps ctx paths p })

    /// The route of the first path that arrives at the page state `state` (what a test did before this module), improved by `improve`.
    let routeTo (ctx: RouteCtx) (paths: UiPath list) (state: string) : UiPathStep list option =
        paths
        |> List.tryPick (fun p -> p.Steps |> List.tryFindIndex (fun st -> pageOf st.To = state) |> Option.map (fun i -> List.take (i + 1) p.Steps))
        |> Option.map (improve ctx paths)

    /// The controls that stage a write and supply no data, one finding each (see `RouteFinding`). Empty when the handover declares no write.
    let findings (ctx: RouteCtx) (paths: UiPath list) : RouteFinding list =
        if not ctx.Writes then []
        else
            let dataless (steps: UiPathStep list) =
                match firstCommit ctx steps with
                | Some c ->
                    let e = evalAt ctx steps c
                    if supplies e then None else e.Control |> Option.bind (fun st -> act st |> Option.map (fun a -> a, steps[c]))
                | None -> None
            let faultBase =
                ctx.Failed |> Set.toList
                |> List.choose (fun f ->
                    paths |> List.tryPick (fun p -> p.Steps |> List.tryFindIndex (fun st -> pageOf st.To = f) |> Option.map (fun i -> List.take (i + 1) p.Steps))
                    |> Option.bind dataless |> Option.map (fun (a, commit) -> f, a, commit))
            let viaPaths =
                paths |> List.indexed |> List.choose (fun (i, p) -> dataless p.Steps |> Option.map (fun (a, commit) -> i + 1, a, commit))
            let controls = (viaPaths |> List.map (fun (_, a, c) -> a, c.From)) @ (faultBase |> List.map (fun (_, a, c) -> a, c.From)) |> List.distinct
            [ for ((_, role, name) as a), state in controls do
                  let commit =
                      (viaPaths |> List.tryPick (fun (_, x, c) -> if x = a && c.From = state then Some c else None))
                      |> Option.orElse (faultBase |> List.tryPick (fun (_, x, c) -> if x = a && c.From = state then Some c else None))
                  yield
                      { Role = role
                        Name = name
                        State = state
                        Faults = faultBase |> List.filter (fun (_, x, c) -> x = a && c.From = state) |> List.map (fun (f, _, _) -> f)
                        Paths = viaPaths |> List.filter (fun (_, x, c) -> x = a && c.From = state) |> List.map (fun (n, _, _) -> n)
                        Alternative =
                            commit |> Option.bind (fun c ->
                                dataRoute ctx paths state c
                                |> Option.bind (fun prefix -> let e = evalAt ctx (prefix @ [ c ]) prefix.Length in e.Control |> Option.bind act)
                                |> Option.map (fun (_, r, n) -> $"{r} '{n}'")) } ]
