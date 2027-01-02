module Factory.Core.Tests.StillWorksTests

open Factory.Core
open Factory.Core.Tests.Support

let private spec = "tests/acceptance/orders-ui/AC-ORD-1.spec.ts"
let private case i state n : AcceptanceCheckCase = { Index = i; State = state; Test = state; Assertions = n }
let private orders = { Criterion = "AC-ORD-1"; Spec = spec; Cases = [ case 0 "ready" 2; case 1 "empty" 1 ] }

let private handover checks : Handover =
    { Id = "H-1"; Digest = ""; Elements = []; Decisions = []; ProtectedPaths = []; EventVocabulary = []; Relationships = []
      AcceptanceSpecs = [ { Path = spec; Hash = "a" } ]; WorkItem = None
      DesignTokens = None; DesignVersion = None; AcceptanceCriteria = []; LoopSpecs = []; References = []; Contracts = []
      Uncovered = []; ApiContracts = []; RequirementRisk = None; RequirementDataClass = None; Ui = []; Tests = None
      ScenarioTests = []; ScenarioSkipped = []; Interfaces = []; ApiContractTexts = []; Dependencies = None; ApiScenarios = []
      Entities = []; PropertyTests = []; Change = None; Units = []; UiUnchecked = []; UiRequired = false; PObserve = []
      AcceptanceChecks = checks; Invariants = []; RelationshipDesigns = []; EventContracts = [] }

let private r title status : AcceptanceTestResult = { File = spec; Title = title; Status = status }

let tests: (string * (unit -> unit)) list =
    [ "still works: a test that passed before and passes now is labelled", fun () ->
          let out = StillWorks.compare (handover (Some [ orders ])) (Some [ r "ready" "passed"; r "empty" "failed" ]) "" [ r "ready" "passed"; r "empty" "passed" ]
          equal [ (spec, "ready") ] out.Labelled "labelled"
          equal true out.Known "known"
      "still works: a test that was red before (the page did not exist) is not labelled and says nothing", fun () ->
          let out = StillWorks.compare (handover (Some [ orders ])) (Some [ r "ready" "failed"; r "empty" "failed" ]) "" [ r "ready" "passed"; r "empty" "passed" ]
          equal [] out.Labelled "labelled"
          equal [] out.Warned "warned"
          equal [] out.Lines "no noise"
      "still works: a test that passed before but fails now is not labelled", fun () ->
          let out = StillWorks.compare (handover (Some [ orders ])) (Some [ r "ready" "passed" ]) "" [ r "ready" "failed" ]
          equal [] out.Labelled "labelled"
      "still works: skipped is never a pass at either end", fun () ->
          let out = StillWorks.compare (handover (Some [ orders ])) (Some [ r "ready" "skipped" ]) "" [ r "ready" "skipped" ]
          equal [] out.Labelled "labelled"
      "still works: a criterion whose every passing test already passed is warned about by name", fun () ->
          let out = StillWorks.compare (handover (Some [ orders ])) (Some [ r "ready" "passed"; r "empty" "passed" ]) "" [ r "ready" "passed"; r "empty" "passed" ]
          equal [ "AC-ORD-1" ] out.Warned "warned"
          check (out.Lines |> List.exists (fun l -> l.StartsWith "AC-ORD-1: every passing test")) "the line names the criterion"
      "still works: one new passing test means no warning, only a count", fun () ->
          let out = StillWorks.compare (handover (Some [ orders ])) (Some [ r "ready" "passed"; r "empty" "failed" ]) "" [ r "ready" "passed"; r "empty" "passed" ]
          equal [] out.Warned "warned"
          check (out.Lines |> List.contains "AC-ORD-1: 1 of 2 passing tests already passed before this run (still works).") "partial line"
      "still works: a case with no check of its own does not count as proof", fun () ->
          let c = { orders with Cases = [ case 0 "ready" 2; case 1 "empty" 0 ] }
          let out = StillWorks.compare (handover (Some [ c ])) (Some [ r "ready" "passed"; r "empty" "passed" ]) "" [ r "ready" "passed"; r "empty" "passed" ]
          equal [ "AC-ORD-1" ] out.Warned "only ready proves it, and it already passed"
      "still works: a baseline that could not run labels nothing and says so once, with the reason", fun () ->
          let out = StillWorks.compare (handover (Some [ orders ])) None "timed out" [ r "ready" "passed" ]
          equal false out.Known "known"
          equal [] out.Labelled "labelled"
          equal 1 out.Lines.Length "one line"
          check (out.Lines.Head.Contains "unknown" && out.Lines.Head.Contains "timed out") "unknown, with the reason"
      "still works: a handover that does not record its checks still labels tests but names no criterion", fun () ->
          let out = StillWorks.compare (handover None) (Some [ r "ready" "passed" ]) "" [ r "ready" "passed" ]
          equal [ (spec, "ready") ] out.Labelled "labelled"
          equal [] out.Warned "no criterion to name" ]
