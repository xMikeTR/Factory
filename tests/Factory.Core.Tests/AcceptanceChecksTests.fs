module Factory.Core.Tests.AcceptanceChecksTests

open Factory.Core
open Factory.Core.Tests.Support

let private el id name inScope : ElementSpec =
    { Id = ElementId id; Name = name; CodeAreas = [ PathPattern.createOrFail "src/**" ]; Risk = Low; InScope = inScope; Repo = None; Why = None; Gaps = []; Kind = None }

let private spec = "tests/acceptance/orders-ui/AC-ORD-1.spec.ts"
let private other = "tests/acceptance/billing-ui/AC-BIL-1.spec.ts"
let private case i state n : AcceptanceCheckCase = { Index = i; State = state; Test = state; Assertions = n }

let private handover checks : Handover =
    { Id = "H-1"; Digest = ""
      Elements = [ el "Shop/Orders UI" "Orders UI" true; el "Shop/Billing UI" "Billing UI" false ]
      Decisions = []; ProtectedPaths = []; EventVocabulary = []; Relationships = []
      AcceptanceSpecs = [ { Path = spec; Hash = "a" }; { Path = other; Hash = "b" } ]; WorkItem = None
      DesignTokens = None; DesignVersion = None; AcceptanceCriteria = []; LoopSpecs = []; References = []; Contracts = []
      Uncovered = []; ApiContracts = []; RequirementRisk = None; RequirementDataClass = None; Ui = []; Tests = None
      ScenarioTests = []; ScenarioSkipped = []; Interfaces = []; ApiContractTexts = []; Dependencies = None; ApiScenarios = []
      Entities = []; PropertyTests = []; Change = None; Units = []; UiUnchecked = []; UiRequired = false; PObserve = []
      AcceptanceChecks = checks; Invariants = []; RelationshipDesigns = []; EventContracts = [] }

let private orders = { Criterion = "AC-ORD-1"; Spec = spec; Cases = [ case 0 "ready" 2; case 1 "loading" 0; case 2 "empty" 0; case 3 "error" 0 ] }

let tests: (string * (unit -> unit)) list =
    [ "acceptance checks: a criterion with no visible case is not refused (designc lists visible cases only, so it can be all holdouts)", fun () ->
          equal [] (AcceptanceChecks.unproven (handover (Some [ { orders with Cases = [] } ]))) "cases: []"

      "acceptance checks: a case with no assertion makes its criterion unproven, naming the missing states in order", fun () ->
          match AcceptanceChecks.unproven (handover (Some [ orders ])) with
          | [ u ] ->
              equal "AC-ORD-1" u.Criterion "criterion"
              equal [ "loading"; "empty"; "error" ] u.States "states"
          | other -> failwithf "expected one unproven criterion, got %A" other
      "acceptance checks: every case with an assertion is proven", fun () ->
          let full = { orders with Cases = orders.Cases |> List.map (fun c -> { c with Assertions = 1 }) }
          equal [] (AcceptanceChecks.unproven (handover (Some [ full ]))) "none"
      "acceptance checks: a criterion outside the run's scope does not count", fun () ->
          let outside = { Criterion = "AC-BIL-1"; Spec = other; Cases = [ case 0 "ready" 0 ] }
          equal [] (AcceptanceChecks.unproven (handover (Some [ outside ]))) "out of scope"
      "acceptance checks: no key means unknown, never unproven", fun () ->
          let h = handover None
          equal [] (AcceptanceChecks.unproven h) "not blocked"
          check (AcceptanceChecks.unknownNote h |> Option.exists (fun n -> n.Contains "does not record which acceptance cases have checks")) "says so once"
          check (AcceptanceChecks.unknownNote (handover (Some [])) |> Option.isNone) "no note when the handover records its checks"
      "acceptance checks: the refusal names the criterion and cases and says the fix is in designc", fun () ->
          let text = AcceptanceChecks.refusal (AcceptanceChecks.unproven (handover (Some [ orders ])))
          check (text.Contains "AC-ORD-1: 'loading', 'empty' and 'error' have no check of its own" || text.Contains "AC-ORD-1: 'loading', 'empty' and 'error' have no check") "names criterion and cases"
          check (text.Contains "Draft the missing checks") "names the designc action"
          check (text.Contains "Send off") "names the pane"
          check (text.Contains "freeze") "says to freeze again"
      "acceptance checks: the handover JSON round-trips the checks, and old JSON without them reads as unknown", fun () ->
          let h = handover (Some [ orders ])
          equal h.AcceptanceChecks (Core.ParseHandover(Core.HandoverJson h)).AcceptanceChecks "round trip"
          equal None (Core.ParseHandover(Core.HandoverJson (handover None))).AcceptanceChecks "absent stays unknown" ]
