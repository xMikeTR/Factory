module Factory.Core.Tests.PlanPreflightTests

open Factory.Core
open Factory.Core.Tests.Support

let private elem id areas inScope : ElementSpec =
    { Id = ElementId id; Name = id; CodeAreas = areas |> List.map (fun (a: string) -> PathPattern.createOrFail a); Risk = Low; InScope = inScope; Repo = None; Why = None; Gaps = []; Kind = None }

let private handover (els: ElementSpec list) : Handover =
    { Id = "H-1"; Digest = ""
      Elements = els
      Decisions = []; ProtectedPaths = []; EventVocabulary = []; Relationships = []; AcceptanceSpecs = []; WorkItem = None
      DesignTokens = None; DesignVersion = None; AcceptanceCriteria = []; LoopSpecs = []; References = []; Contracts = []
      Uncovered = []; ApiContracts = []; RequirementRisk = None; RequirementDataClass = None; Ui = []; Tests = None
      ScenarioTests = []; ScenarioSkipped = []; Interfaces = []; ApiContractTexts = []; Dependencies = None; ApiScenarios = []
      Entities = []
      PropertyTests = []; Change = None; Units = []; UiUnchecked = []; UiRequired = false; PObserve = []; AcceptanceChecks = None; Invariants = []; RelationshipDesigns = []; EventContracts = [] }

let private ofKind kind (e: ElementSpec) = { e with Kind = Some kind }

// ---- L7: designc gives a component its container's code area (code_from), so the same areas sit on both
let private verify = Automated { Name = "t"; Kind = SelfSeeded; Run = "dotnet test"; Cleanup = Some "true"; TimeoutSeconds = 60 }
let private inherited =
    let area = [ "src/Api/**" ]
    let el id kind areas : ElementSpec = { elem id areas true with Kind = Some kind }
    { handover [ el "Loss/API" "container" area; el "Loss/API/Pages" "component" area; el "Loss/API/Bare" "component" [] ] with
        Decisions = [ { Id = DecisionId "D-1"; Statement = "pages page"; Binds = [ ElementId "Loss/API/Pages" ]; Checks = [] } ] }
let private task id els writes covers : PlannedTask =
    { Id = TaskId id; Title = id; Instructions = ""; Elements = els |> List.map ElementId; Writes = writes |> List.map PathPattern.createOrFail; TestWrites = []
      DependsOn = []; Covers = covers |> List.map DecisionId; Verify = [ verify ]; Unit = None }
let private validate h tasks = PlanValidator.validate h { HandoverId = "H-1"; HandoverDigest = ""; Tasks = tasks }
let private errs = function Ok _ -> [] | Error (es: PlanError list) -> es

let tests: (string * (unit -> unit)) list =
    [ "preflight: an in-scope element without a code area is an error that names it and says what to do", fun () ->
          let errs = PlanPreflight.check (handover [ elem "Api" [ "src/api/**" ] true; elem "Portal" [] true ])
          equal 1 errs.Length "one error"
          check (errs.Head.Contains "Portal has no code area, own or inherited from its container") "names the element"
          check (errs.Head.Contains "Suggest code areas (or give it or its container d.code), freeze again") "says what to do"

      "preflight: every in-scope element with a code area is fine", fun () ->
          equal [] (PlanPreflight.check (handover [ elem "Api" [ "src/api/**" ] true; elem "Portal" [ "ui/**" ] true ])) "ok"

      "preflight: context-only elements are not checked", fun () ->
          equal [] (PlanPreflight.check (handover [ elem "Api" [ "src/api/**" ] true; elem "Stripe" [] false ])) "ok"

      "preflight: a person or system in scope without code passes; a component or container without code fails", fun () ->
          let h kind = handover [ elem "Api" [ "src/api/**" ] true; ofKind kind (elem "X" [] true) ]
          equal [] (PlanPreflight.check (h "person")) "person"
          equal [] (PlanPreflight.check (h "softwareSystem")) "system"
          check ((PlanPreflight.check (h "component")).Length = 1) "component"
          check ((PlanPreflight.check (h "container")).Length = 1) "container"

      "preflight: nothing in scope is an error", fun () ->
          check ((PlanPreflight.check (handover [ elem "Stripe" [] false ])).Length = 1) "empty scope"
          check ((PlanPreflight.check (handover [])).Length = 1) "no elements"

      "brief: lists each in-scope element with its globs, and leaves context-only ones out", fun () ->
          let s = (PlanPreflight.briefSection (handover [ elem "Api" [ "src/api/**"; "src/shared/**" ] true; elem "Stripe" [ "x/**" ] false ])).Value
          check (s.StartsWith "## Where you may write") "heading"
          check (s.Contains "- Api (Api): `src/api/**`, `src/shared/**`") "line"
          check (not (s.Contains "Stripe")) "context-only left out"
          equal None (PlanPreflight.briefSection (handover [])) "nothing in scope"

      "errors: normalise sorts and dedupes, so equal sets compare equal", fun () ->
          equal (PlanPreflight.normalise [ "b"; "a"; "b" ]) (PlanPreflight.normalise [ "a"; " b " ]) "same"
          check (PlanPreflight.normalise [ "a" ] <> PlanPreflight.normalise [ "a"; "c" ]) "different"

      "errors: unknown elements are reported with design guidance; other errors give none", fun () ->
          let e = "Task T-1 references element 'Ledger', which is not in the handover package."
          let g = (PlanPreflight.guidance [ e; e ]).Value
          check (g.Contains "The plan needs elements the handover does not carry: Ledger.") "names"
          check (g.Contains "freeze again") "advice"
          check (g.Contains "own or inherited from their container") "says the element may be in the design without a code area"
          equal None (PlanPreflight.guidance [ "Task T-1 has no writes." ]) "none"

      "inherited code: a container and its component sharing areas pass the preflight", fun () ->
          equal [] (PlanPreflight.check { inherited with Elements = inherited.Elements |> List.filter (fun e -> e.Id <> ElementId "Loss/API/Bare") }) "ok"
          check ((PlanPreflight.check inherited).Length = 1) "only the component with no area, own or inherited, fails"

      "inherited code: a task linking the component writes inside the inherited areas and covers the decision bound to it", fun () ->
          let ok = validate inherited [ task "T-1" [ "Loss/API/Pages" ] [ "src/Api/Pages/**" ] [ "D-1" ] ]
          check (Result.isOk ok) $"%A{ok}"
          let es = errs (validate inherited [ task "T-1" [ "Loss/API" ] [ "src/Api/**" ] [ "D-1" ] ])
          check (es |> List.exists (function CoverWithoutBinding _ -> true | _ -> false)) "the container alone cannot cover a decision bound to the component"

      "inherited code: a write by a component with no code area says so, and an unknown element says why it may be missing", fun () ->
          let es = errs (validate inherited [ task "T-1" [ "Loss/API/Bare" ] [ "src/Api/x/**" ] []; task "T-2" [ "Loss/Person" ] [ "src/Api/**" ] [] ])
          let text = es |> List.map PlanError.describe |> String.concat "\n"
          check (es |> List.exists (function WriteElementWithoutCode(_, _, [ e ]) -> e = ElementId "Loss/API/Bare" | _ -> false)) $"%A{es}"
          check (text.Contains "has no code area (own or inherited from its container)") "write error"
          check (not ((es |> List.filter (function WriteElementWithoutCode _ -> true | _ -> false) |> List.map PlanError.describe |> String.concat "").Contains "narrow the path")) "no misleading advice"
          check (text.Contains "is not in the handover package. If the element is in the design, it has no code area (own or inherited)") "unknown element"
          equal [ "Loss/Person" ] (PlanPreflight.missingElements (es |> List.map PlanError.describe)) "still recognised as missing"

      "plan-ability: a decision that binds no in-scope element with a code area can never be covered", fun () ->
          let d id binds : BoundDecision = { Id = DecisionId id; Statement = "s"; Binds = binds |> List.map ElementId; Checks = [] }
          let h decisions = { handover [ elem "Api" [ "src/api/**" ] true; ofKind "person" (elem "Bare" [] true); elem "Stripe" [ "x/**" ] false ] with Decisions = decisions }
          equal [] (PlanPreflight.check (h [ d "D-1" [ "Api" ]; d "D-2" [ "Bare"; "Api" ] ])) "one plannable element is enough"
          let issues = PlanPreflight.issues (h [ d "D-3" [ "Bare" ]; d "D-4" [ "Stripe" ]; d "D-5" [ "Gone" ]; d "D-6" [] ])
          equal [ "D-3"; "D-4"; "D-5"; "D-6" ] (issues |> List.choose (fun i -> i.Decision)) "each unplannable decision"
          check (issues |> List.forall (fun i -> i.Code = "DECISION_NOT_PLANNABLE")) "code"
          // And the validator agrees: whatever the plan, nothing can cover D-3.
          let t = task "T-1" [ "Api" ] [ "src/api/x.cs" ] [ ]
          check (errs (validate (h [ d "D-3" [ "Bare" ] ]) [ t ]) |> List.contains (UncoveredDecision (DecisionId "D-3"))) "UncoveredDecision is certain" ]
