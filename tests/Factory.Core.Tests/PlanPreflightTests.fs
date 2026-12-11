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
      PropertyTests = []; Change = None; Units = [] }

let private ofKind kind (e: ElementSpec) = { e with Kind = Some kind }

let tests: (string * (unit -> unit)) list =
    [ "preflight: an in-scope element without a code area is an error that names it and says what to do", fun () ->
          let errs = PlanPreflight.check (handover [ elem "Api" [ "src/api/**" ] true; elem "Portal" [] true ])
          equal 1 errs.Length "one error"
          check (errs.Head.Contains "Portal has no code area (d.code)") "names the element"
          check (errs.Head.Contains "Suggest code areas, freeze again") "says what to do"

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
          check (g.Contains "The plan needs elements the model doesn't have: Ledger.") "names"
          check (g.Contains "freeze again") "advice"
          equal None (PlanPreflight.guidance [ "Task T-1 has no writes." ]) "none" ]
