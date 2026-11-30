module Factory.Core.Tests.ProbeTests

open Factory.Core
open Factory.Core.Tests.Support

let private elem id inScope : ElementSpec =
    { Id = ElementId id; Name = id; CodeAreas = []; Risk = Low; InScope = inScope; Repo = None }

let private t path cmd : NamedTest = { Kind = "acceptance"; Path = path; Command = cmd; Via = None }

let private handover (tests: TestMap option) : Handover =
    { Id = "H-1"; Digest = ""
      Elements = [ elem "Api" true; elem "Portal" true; elem "Engine" true; elem "Ctx" false ]
      Decisions = []; ProtectedPaths = []; EventVocabulary = []; Relationships = []; AcceptanceSpecs = []; WorkItem = None
      DesignTokens = None; DesignVersion = None; AcceptanceCriteria = []; LoopSpecs = []; References = []; Contracts = []
      Uncovered = []; ApiContracts = []; RequirementRisk = None; RequirementDataClass = None; Ui = []; Tests = tests
      ScenarioTests = []; ScenarioSkipped = []; Interfaces = []; ApiContractTexts = []; Dependencies = None; ApiScenarios = []
      Entities = [] }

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
      DependsOn = []; Covers = covers |> List.map DecisionId; Verify = [] }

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
          equal 1 (Core.ProbePlanErrors("{", "{")).Length "unparsable probe is an error" ]
