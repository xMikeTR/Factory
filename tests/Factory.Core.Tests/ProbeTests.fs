module Factory.Core.Tests.ProbeTests

open Factory.Core
open Factory.Core.Tests.Support

let private elem id inScope : ElementSpec =
    { Id = ElementId id; Name = id; CodeAreas = []; Risk = Low; InScope = inScope; Repo = None; Why = None; Gaps = []; Kind = None }

let private t path cmd : NamedTest = { Kind = "acceptance"; Path = path; Command = cmd; Via = None }

let private handover (tests: TestMap option) : Handover =
    { Id = "H-1"; Digest = ""
      Elements = [ elem "Api" true; elem "Portal" true; elem "Engine" true; elem "Ctx" false ]
      Decisions = []; ProtectedPaths = []; EventVocabulary = []; Relationships = []; AcceptanceSpecs = []; WorkItem = None
      DesignTokens = None; DesignVersion = None; AcceptanceCriteria = []; LoopSpecs = []; References = []; Contracts = []
      Uncovered = []; ApiContracts = []; RequirementRisk = None; RequirementDataClass = None; Ui = []; Tests = tests
      ScenarioTests = []; ScenarioSkipped = []; Interfaces = []; ApiContractTexts = []; Dependencies = None; ApiScenarios = []
      Entities = []
      PropertyTests = []; Change = None; Units = []; UiUnchecked = []; UiRequired = false; PObserve = []; AcceptanceChecks = None; Invariants = []; RelationshipDesigns = []; EventContracts = [] }

let private map: TestMap =
    { Elements =
        [ { Element = "Api"; Repo = None; FailToPass = [ t "tests/acceptance/api/AC-1.spec.ts" (Some "npx playwright test a1"); t "tests/acceptance/api/AC-2.spec.ts" (Some "npx playwright test a2") ]; PassToPass = [] }
          { Element = "Portal"; Repo = None; FailToPass = [ t "ui/p.test.tsx" (Some "npx vitest run p"); t "ui/q.test.tsx" None ]; PassToPass = [] }
          { Element = "Ctx"; Repo = None; FailToPass = [ t "tests/ctx.spec.ts" (Some "x") ]; PassToPass = [] } ]
      Unmapped = [] }

let private out name code tail : VerifyOutcome = { Name = name; ExitCode = code; DurationMs = 1L; OutputTail = tail }
let private pass el path = out (Probe.nameOf el path) 0 ""
let private fail el path = out (Probe.nameOf el path) 1 "expected 2 rows, got 0"

let private task id (els: string list) covers instructions : PlannedTask =
    { Id = TaskId id; Title = ""; Instructions = instructions; Elements = els |> List.map ElementId; Writes = []; TestWrites = []
      DependsOn = []; Covers = covers |> List.map DecisionId; Verify = []; Unit = None }

let private verdictOf el (ps: ElementProbe list) = (ps |> List.find (fun p -> p.Element = el)).Verdict

let tests: (string * (unit -> unit)) list =
    [ "probe: checks are each in-scope element's fail_to_pass tests with a command; context-only elements are not probed", fun () ->
          let cs = Probe.checks (handover (Some map))
          equal [ "Api"; "Portal"; "Engine" ] (cs |> List.map fst) "elements"
          equal 2 (cs |> List.find (fst >> (=) "Api") |> snd).Length "api checks"
          equal [ "ui/p.test.tsx" ] (cs |> List.find (fst >> (=) "Portal") |> snd |> List.map (fun c -> c.Path)) "a test without a command is not run"
          equal [] (cs |> List.find (fst >> (=) "Engine") |> snd) "no tests"

      "probe: no test map means every element is unproven, never satisfied", fun () ->
          let ps = Probe.judge (Probe.checks (handover None)) []
          check (ps |> List.forall (fun p -> p.Verdict = ProbeVerdict.Unproven)) "all unproven"

      "probe: every check passing on the base is satisfied; some is partly; none is not satisfied", fun () ->
          let cs = Probe.checks (handover (Some map))
          let all = Probe.judge cs [ pass "Api" "tests/acceptance/api/AC-1.spec.ts"; pass "Api" "tests/acceptance/api/AC-2.spec.ts"; fail "Portal" "ui/p.test.tsx" ]
          equal ProbeVerdict.Satisfied (verdictOf "Api" all) "api"
          equal ProbeVerdict.NotSatisfied (verdictOf "Portal" all) "portal"
          equal ProbeVerdict.Unproven (verdictOf "Engine" all) "engine"
          let some = Probe.judge cs [ pass "Api" "tests/acceptance/api/AC-1.spec.ts"; fail "Api" "tests/acceptance/api/AC-2.spec.ts" ]
          let api = some |> List.find (fun p -> p.Element = "Api")
          equal ProbeVerdict.Partly api.Verdict "partly"
          equal [ "tests/acceptance/api/AC-2.spec.ts" ] api.Failed "still failing"

      "probe: a check with no outcome, or one the sandbox could not run, never makes an element satisfied", fun () ->
          let cs = Probe.checks (handover (Some map))
          let missing = Probe.judge cs [ pass "Api" "tests/acceptance/api/AC-1.spec.ts" ]
          equal ProbeVerdict.Partly (verdictOf "Api" missing) "one not run"
          let env = Probe.judge cs [ out (Probe.nameOf "Portal" "ui/p.test.tsx") 127 "npx: not found" ]
          equal ProbeVerdict.Unrunnable (verdictOf "Portal" env) "environment only"

      "probe: the brief names satisfied, partly and unrunnable elements, and says nothing when nothing changes the plan", fun () ->
          let cs = Probe.checks (handover (Some map))
          let quiet = Probe.report "H-1" "abc123" (Probe.judge cs [ fail "Api" "tests/acceptance/api/AC-1.spec.ts"; fail "Api" "tests/acceptance/api/AC-2.spec.ts"; fail "Portal" "ui/p.test.tsx" ])
          equal None (Probe.briefSection quiet) "quiet"
          let r = Probe.report "H-1" "abc123" (Probe.judge cs [ pass "Api" "tests/acceptance/api/AC-1.spec.ts"; pass "Api" "tests/acceptance/api/AC-2.spec.ts" ])
          let b = (Probe.briefSection r).Value
          check (b.Contains "## Baseline probe") "heading"
          check (b.Contains "Api: already satisfied") "satisfied line"
          check (b.Contains "abc123") "commit"
          check (b.Contains "SATISFIED:") "how to keep a task"

      "probe: the plan rule refuses a task on satisfied elements only, unless it covers a decision or says why", fun () ->
          let cs = Probe.checks (handover (Some map))
          let r = Probe.report "H-1" "abc123" (Probe.judge cs [ pass "Api" "tests/acceptance/api/AC-1.spec.ts"; pass "Api" "tests/acceptance/api/AC-2.spec.ts" ])
          let plan tasks : Plan = { HandoverId = "H-1"; HandoverDigest = ""; Tasks = tasks }
          let errs = Probe.planErrors r (plan [ task "T-1" [ "Api" ] [] "Add the endpoint"; task "T-2" [ "Api"; "Portal" ] [] ""; task "T-3" [ "Api" ] [ "D-1" ] ""; task "T-4" [ "Api" ] [] "SATISFIED: the response must also carry totals" ])
          equal 1 errs.Length "only T-1"
          check (errs.Head.StartsWith "Task T-1 only touches Api") "message names the task and element"

      "probe: probe.json round-trips, and a wrong schema or verdict is an error", fun () ->
          let cs = Probe.checks (handover (Some map))
          let r = Probe.report "H-1" "abc123" (Probe.judge cs [ pass "Api" "tests/acceptance/api/AC-1.spec.ts"; fail "Api" "tests/acceptance/api/AC-2.spec.ts" ])
          equal (Ok r) (Probe.ofJson (Probe.toJson r)) "round trip"
          check (Result.isError (Probe.ofJson """{"schema":"x"}""")) "schema"
          check (Result.isError (Probe.ofJson """{"schema":"factory.probe/1","handover":"H","commit":"c","elements":[{"element":"A","verdict":"done","passed":[],"failed":[]}]}""")) "verdict"
          check (Result.isError (Probe.ofJson "{")) "parse"

      "probe: interop gives the brief and plan errors from probe.json text", fun () ->
          let h = handover (Some map)
          let json = Core.JudgeProbe(h, "abc123", Core.ProbeChecks h, [ pass "Api" "tests/acceptance/api/AC-1.spec.ts"; pass "Api" "tests/acceptance/api/AC-2.spec.ts" ])
          check (Core.ProbeBrief(json).Contains "Api: already satisfied") "brief"
          equal [||] (Core.ProbePlanErrors(json, "{")) "unparsable plan is the validator's to report"
          equal 1 (Core.ProbePlanErrors("{", "{")).Length "unparsable probe is an error"

      "probe: a check goes to its test-map element's repo, which beats the handover element's repo", fun () ->
          let h =
              { handover (Some { map with Elements = [ { (map.Elements.[0]) with Repo = Some "Api" }; { (map.Elements.[1]) with Repo = None } ] }) with
                  Elements = [ { elem "Api" true with Repo = Some "Ui" }; { elem "Portal" true with Repo = Some "Ui" } ] }
          let cs = Probe.checks h |> List.collect snd
          check (cs |> List.filter (fun c -> c.Element = "Api") |> List.forall (fun c -> c.Repo = "Api")) "test map repo beats handover repo"
          equal [ "Ui" ] (cs |> List.filter (fun c -> c.Element = "Portal") |> List.map (fun c -> c.Repo)) "handover repo is the fallback"
          equal [ "." ] (Probe.checks (handover (Some map)) |> List.collect snd |> List.map (fun _ -> Probe.route [ "." ] { cs.Head with Repo = "" }) |> List.choose (function Ok r -> Some r | Error _ -> None) |> List.distinct) "single repo routes everything to its checkout"
          equal (Ok "Api") (Probe.route [ "Api"; "Ui" ] cs.Head) "split routes by repo"

      "probe: a check whose repo is unknown is not run, so its element is never satisfied", fun () ->
          let c = { Element = "Api"; Repo = "Nope"; Path = "a.spec"; Command = "x"; Name = Probe.nameOf "Api" "a.spec" }
          check (Result.isError (Probe.route [ "Api"; "Ui" ] c)) "unknown repo"
          check (Result.isError (Probe.route [ "Api"; "Ui" ] { c with Repo = "" })) "no repo"
          check ((match Probe.route [ "Api"; "Ui" ] c with Error m -> m | _ -> "").Contains "Nope") "reason names the repo"
          let ps = Probe.judge [ "Api", [ c ] ] []
          check (verdictOf "Api" ps <> ProbeVerdict.Satisfied) "never satisfied"

      "probe: a factory.probe/1 file still reads, as one commit under \".\"; /2 round-trips commits", fun () ->
          let old = """{"schema":"factory.probe/1","handover":"H","commit":"c1","elements":[{"element":"A","verdict":"satisfied","passed":["p"],"failed":[]}]}"""
          let r = (match Probe.ofJson old with Ok r -> r | Error m -> failwith m)
          equal (Map [ ".", "c1" ]) r.Commits "mapped"
          let two = Probe.reportOf "H" [ "Api", "a1"; "Ui", "u1" ] r.Elements
          let json = Probe.toJson two
          check (json.Contains "factory.probe/2") "writes /2"
          check (not (json.Contains "factory.probe/1")) "never /1"
          equal (Ok two) (Probe.ofJson json) "round trip"

      "probe: the brief names the repo of each commit; a single repo reads as before", fun () ->
          let cs = Probe.checks (handover (Some map))
          let els = Probe.judge cs [ pass "Api" "tests/acceptance/api/AC-1.spec.ts"; pass "Api" "tests/acceptance/api/AC-2.spec.ts" ]
          let b = (Probe.briefSection (Probe.reportOf "H-1" [ "Api", "a1"; "Ui", "u1" ] els)).Value
          check (b.Contains "base branch (Api a1, Ui u1) before any change") "names repos"
          let one = (Probe.briefSection (Probe.report "H-1" "abc123" els)).Value
          check (one.Contains "base branch (abc123) before any change") "single repo unchanged" ]
