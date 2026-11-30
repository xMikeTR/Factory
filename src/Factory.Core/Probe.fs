namespace Factory.Core

open System
open System.Collections.Generic
open System.Text.Json.Nodes

/// One requirement-level check the probe runs on the base branch before planning: an element's `fail_to_pass` test from the
/// handover's test map (designc `tests.json`) that names a command. Its `Name` is unique per element and test path.
/// `Repo` is the repo the check belongs to in a split run: the test map's element repo, else the handover element's, else "".
type ProbeCheck = { Element: string; Repo: string; Path: string; Command: string; Name: string }

/// What the base branch shows for one in-scope element, before any task runs.
[<RequireQualifiedAccess>]
type ProbeVerdict =
    /// Every requirement-level check of the element passed with no change: the behaviour is already there.
    | Satisfied
    /// Some passed, some failed: only the failing ones are work.
    | Partly
    /// Every check ran against the code and failed: normal work.
    | NotSatisfied
    /// Nothing to run (no fail_to_pass test with a command): the probe cannot tell, so the element is planned as usual.
    | Unproven
    /// Every failure was the sandbox's (exit 127, NU1301, MSB1003, could_not_run): nothing ran against the code.
    | Unrunnable

type ElementProbe = { Element: string; Verdict: ProbeVerdict; Passed: string list; Failed: string list }

/// `Commits` is the base-branch commit probed, per repo. A single-repo run has one entry keyed ".".
type ProbeReport = { HandoverId: string; Commits: Map<string, string>; Elements: ElementProbe list }

/// The baseline probe: is a requirement already met by the code as it stands? Pure: the Factory runs the commands on a
/// baseline checkout and hands the outcomes in. The probe never decides that work is done; it tells the planner, and the
/// plan validator refuses a task that only touches satisfied elements unless the planner says why it is still needed.
[<RequireQualifiedAccess>]
module Probe =

    let private verdictWord =
        function
        | ProbeVerdict.Satisfied -> "satisfied"
        | ProbeVerdict.Partly -> "partly"
        | ProbeVerdict.NotSatisfied -> "not_satisfied"
        | ProbeVerdict.Unproven -> "unproven"
        | ProbeVerdict.Unrunnable -> "unrunnable"

    let private ofWord =
        function
        | "satisfied" -> Some ProbeVerdict.Satisfied
        | "partly" -> Some ProbeVerdict.Partly
        | "not_satisfied" -> Some ProbeVerdict.NotSatisfied
        | "unproven" -> Some ProbeVerdict.Unproven
        | "unrunnable" -> Some ProbeVerdict.Unrunnable
        | _ -> None

    let nameOf (element: string) (path: string) = $"probe {element} :: {path}"

    /// The in-scope elements and the checks the probe runs for each. A handover with no test map gives every in-scope element
    /// and no checks (all Unproven). Context-only elements (InScope = false) are not work, so they are not probed.
    let checks (h: Handover) : (string * ProbeCheck list) list =
        let byElement =
            h.Tests
            |> Option.map (fun m -> m.Elements |> List.map (fun e -> e.Element, e) |> Map.ofList)
            |> Option.defaultValue Map.empty
        h.Elements
        |> List.filter (fun e -> e.InScope)
        |> List.map (fun e ->
            let id = e.Id.Value
            let mapped = byElement |> Map.tryFind id
            let tests = mapped |> Option.map (fun m -> m.FailToPass) |> Option.defaultValue []
            let repo = mapped |> Option.bind (fun m -> m.Repo) |> Option.orElse e.Repo |> Option.defaultValue ""
            id,
            tests
            |> List.choose (fun t ->
                t.Command |> Option.map (fun c -> { Element = id; Repo = repo; Path = t.Path; Command = c; Name = nameOf id t.Path }))
            |> List.distinctBy (fun c -> c.Path))

    /// Where a check runs. A single-repo run (`repos` = ["."]) runs every check on its one checkout. In a split run the check's
    /// repo must be one of the run's repos: Ok repo, or Error with the reason the check is not run (so it is never satisfied).
    let route (repos: string list) (c: ProbeCheck) : Result<string, string> =
        let all = String.concat ", " repos
        match repos with
        | [ "." ] -> Ok "."
        | _ when List.contains c.Repo repos -> Ok c.Repo
        | _ when c.Repo = "" -> Error $"{c.Name}: no repo named by the test map or the handover element, so it was not run"
        | _ -> Error $"{c.Name}: repo {c.Repo} is not a repo of this run ({all}), so it was not run"

    let private environmental (o: VerifyOutcome) =
        match IntegrationRun.classify [ o ] with
        | IntegrationReading.Unrunnable _ -> true
        | IntegrationReading.CodeFailures -> false

    /// Judges each element from the outcomes of its checks (matched by Name). A check with no outcome counts as not run,
    /// so it can never make an element Satisfied.
    let judge (elementChecks: (string * ProbeCheck list) list) (outcomes: VerifyOutcome list) : ElementProbe list =
        let byName = outcomes |> List.map (fun o -> o.Name, o) |> Map.ofList
        elementChecks
        |> List.map (fun (element, cs) ->
            let results = cs |> List.map (fun c -> c, Map.tryFind c.Name byName)
            let passed = results |> List.choose (fun (c, o) -> match o with Some o when o.ExitCode = 0 -> Some c.Path | _ -> None)
            let failedRan = results |> List.choose (fun (c, o) -> match o with Some o when o.ExitCode <> 0 && not (environmental o) -> Some c.Path | _ -> None)
            let notRun = results |> List.choose (fun (c, o) -> match o with None -> Some c.Path | Some o when environmental o -> Some c.Path | _ -> None)
            let verdict =
                if cs.IsEmpty then ProbeVerdict.Unproven
                elif passed.Length = cs.Length then ProbeVerdict.Satisfied
                elif passed.IsEmpty && failedRan.IsEmpty then ProbeVerdict.Unrunnable
                elif passed.IsEmpty then ProbeVerdict.NotSatisfied
                else ProbeVerdict.Partly
            { Element = element; Verdict = verdict; Passed = passed; Failed = failedRan @ notRun })

    let reportOf (handoverId: string) (commits: (string * string) list) (elements: ElementProbe list) : ProbeReport =
        { HandoverId = handoverId; Commits = Map.ofList commits; Elements = elements }

    /// A single-repo run's report: one commit, keyed ".".
    let report (handoverId: string) (commit: string) (elements: ElementProbe list) : ProbeReport =
        reportOf handoverId [ ".", commit ] elements

    /// The commit(s) for prose: a bare sha for one unnamed repo, else "repo sha, repo sha".
    let private commitText (r: ProbeReport) =
        match Map.toList r.Commits with
        | [ ".", sha ] -> sha
        | cs -> cs |> List.map (fun (repo, sha) -> $"{repo} {sha}") |> String.concat ", "

    let satisfied (r: ProbeReport) =
        r.Elements |> List.filter (fun e -> e.Verdict = ProbeVerdict.Satisfied) |> List.map (fun e -> e.Element) |> Set.ofList

    /// Nothing in the report changes what the planner should do (every element unproven or plainly not satisfied).
    let isQuiet (r: ProbeReport) =
        r.Elements |> List.forall (fun e -> e.Verdict = ProbeVerdict.Unproven || e.Verdict = ProbeVerdict.NotSatisfied)

    let private code (s: string) = "`" + s + "`"
    let private codes (xs: string list) = xs |> List.map code |> String.concat ", "

    /// The planner brief's "## Baseline probe" section, or None when the probe has nothing to say.
    let briefSection (r: ProbeReport) : string option =
        if isQuiet r then None
        else
            let lines = ResizeArray<string>()
            lines.Add "## Baseline probe"
            lines.Add $"The handover's frozen tests were run on the base branch ({commitText r}) before any change."
            for e in r.Elements do
                match e.Verdict with
                | ProbeVerdict.Satisfied ->
                    lines.Add($"- {e.Element}: already satisfied, every test passes today: {codes e.Passed}.")
                | ProbeVerdict.Partly ->
                    lines.Add($"- {e.Element}: partly satisfied. Passing: {codes e.Passed}. Still failing: {codes e.Failed}. Plan only for what still fails.")
                | ProbeVerdict.Unrunnable ->
                    lines.Add($"- {e.Element}: the sandbox could not run {codes e.Failed}, so the probe cannot tell; plan it as usual.")
                | ProbeVerdict.NotSatisfied | ProbeVerdict.Unproven -> ()
            lines.Add "Plan no task whose elements are all already satisfied, unless a bound decision needs a change there. If you plan one, start its `instructions` with \"SATISFIED:\" and say what still has to change; the plan is refused otherwise."
            Some(String.Join("\n", lines))

    /// Plan rule: a task whose every element is satisfied on the base branch, that covers no decision, is refused unless
    /// its instructions start "SATISFIED:" (the planner's stated reason). Elements are matched by id.
    let planErrors (r: ProbeReport) (plan: Plan) : string list =
        let ok = satisfied r
        plan.Tasks
        |> List.filter (fun t ->
            not t.Elements.IsEmpty
            && t.Elements |> List.forall (fun e -> ok.Contains e.Value)
            && t.Covers.IsEmpty
            && not (t.Instructions.TrimStart().StartsWith("SATISFIED:", StringComparison.Ordinal)))
        |> List.map (fun t ->
            let els = t.Elements |> List.map (fun e -> e.Value) |> String.concat ", "
            $"Task {t.Id.Value} only touches {els}, which the baseline probe found already satisfied (every frozen test passes on {commitText r}). Drop the task, or start its instructions with \"SATISFIED:\" and say what still has to change.")

    // ---- probe.json (the run directory's record; the ledger row carries the same payload) ----

    let toJson (r: ProbeReport) : string =
        let strs (xs: string list) = JsonArray(xs |> List.map (fun s -> JsonValue.Create s :> JsonNode) |> Array.ofList)
        let els =
            r.Elements
            |> List.map (fun e ->
                JsonObject(
                    dict [ "element", JsonValue.Create e.Element :> JsonNode
                           "verdict", JsonValue.Create(verdictWord e.Verdict) :> JsonNode
                           "passed", strs e.Passed :> JsonNode
                           "failed", strs e.Failed :> JsonNode ]) :> JsonNode)
        let o =
            JsonObject(
                dict [ "schema", JsonValue.Create "factory.probe/2" :> JsonNode
                       "handover", JsonValue.Create r.HandoverId :> JsonNode
                       "commits", JsonObject(r.Commits |> Map.toSeq |> Seq.map (fun (k, v) -> KeyValuePair<string, JsonNode>(k, JsonValue.Create v :> JsonNode))) :> JsonNode
                       "elements", JsonArray(Array.ofList els) :> JsonNode ])
        o.ToJsonString()

    let ofJson (text: string) : Result<ProbeReport, string> =
        try
            let o = JsonNode.Parse(text).AsObject()
            let schema = o.["schema"].GetValue<string>()
            if schema <> "factory.probe/1" && schema <> "factory.probe/2" then Error "probe.json: schema is not factory.probe/2 (or the older /1)"
            else
                let strs (n: JsonNode) = n.AsArray() |> Seq.map (fun x -> x.GetValue<string>()) |> List.ofSeq
                let els =
                    o.["elements"].AsArray()
                    |> Seq.map (fun n ->
                        let e = n.AsObject()
                        let element = e.["element"].GetValue<string>()
                        match ofWord (e.["verdict"].GetValue<string>()) with
                        | Some v -> Ok { Element = element; Verdict = v; Passed = strs e.["passed"]; Failed = strs e.["failed"] }
                        | None -> Error $"probe.json: unknown verdict for {element}")
                    |> List.ofSeq
                match els |> List.tryPick (function Error m -> Some m | Ok _ -> None) with
                | Some m -> Error m
                | None ->
                    // /1 had one commit for the one repo: it reads as the single entry ".".
                    let commits =
                        if schema = "factory.probe/1" then Map [ ".", o.["commit"].GetValue<string>() ]
                        else o.["commits"].AsObject() |> Seq.map (fun kv -> kv.Key, kv.Value.GetValue<string>()) |> Map.ofSeq
                    Ok { HandoverId = o.["handover"].GetValue<string>(); Commits = commits
                         Elements = els |> List.choose (function Ok e -> Some e | Error _ -> None) }
        with ex -> Error $"probe.json does not parse: {ex.Message}"
