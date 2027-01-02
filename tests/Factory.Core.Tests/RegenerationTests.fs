module Factory.Core.Tests.RegenerationTests

open Factory.Core
open Factory.Core.Tests.Support

let private examples = System.IO.Path.Combine(__SOURCE_DIRECTORY__, "..", "..", "examples", "fares-v3")
let private before =
    match Json.parseHandover (System.IO.File.ReadAllText(System.IO.Path.Combine(examples, "handover.json"))) with
    | Ok h -> h
    | Error es -> failwithf "%A" es
let private plan =
    match Json.parsePlan (System.IO.File.ReadAllText(System.IO.Path.Combine(examples, "plan.json"))) with
    | Ok x -> x
    | Error es -> failwithf "%A" es

// T-001 and T-004 are on the Bookings DB, T-002 on the Fares API, T-003 on the Escalation Worker.
let private api = "Fares Platform/Fares API"
let private worker = "Fares Platform/Escalation Worker"
let private db = "Fares Platform/Bookings DB"
let private t ids = ids |> List.map TaskId
let private all = t [ "T-001"; "T-002"; "T-003"; "T-004" ]
let private rerun (after: Handover) = (Regeneration.between before after plan).Rerun
let private refreeze (h: Handover) = { h with Id = "H-next"; Digest = "sha256:next"; DesignVersion = Some "r-next" }

let private arrow (timeout: string) : RelationshipDesign =
    { From = worker; To = "Weather Vendor"; Label = "Fetches"; Properties = [ "d.timeout", timeout; "d.retry.max", "3" ] }
let private withArrow = { before with RelationshipDesigns = [ arrow "2000" ] }

let private iface element role from to' : ElementInterface =
    { Element = element; Role = role; From = from; To = to'; Kind = "operation"; Id = "getBooking"; Method = Some "GET"
      Path = Some "/bookings/{id}"; File = Some "contracts/fares.yaml"; Version = "1" }
let private contractText (text: string) : UiText = { Path = "contracts/fares.yaml"; Sha256 = "x"; Text = text }
let private withContract =
    { before with
        Interfaces = [ iface worker "calls" worker api; iface api "serves" worker api ]
        ApiContracts = [ "contracts/fares.yaml" ]
        ApiContractTexts = [ contractText "openapi: 3.0.0" ] }

let private elementNamed (h: Handover) id = h.Elements |> List.find (fun e -> e.Id = ElementId id)
let private edit (h: Handover) id (f: ElementSpec -> ElementSpec) = { h with Elements = h.Elements |> List.map (fun e -> if e.Id = ElementId id then f e else e) }

let private criterion element : AcceptanceCriterion = { Id = "AC-1"; Element = element; Text = "Given a booking" }
let private invariant scope : ModelInvariant =
    { Id = "INV-1"; Severity = Hard; Why = "w"; Fix = "f"; Scope = scope |> List.map ElementId; Rule = StructuredLogging }

let private event fieldType : EventContract =
    { Pack = "orders"; EventName = "OrderPlaced"; EventVersion = "v"; Publishers = [ api ]; Consumers = [ db ]
      EventFields = [ { FieldName = "total"; Kind = Primitive fieldType } ]; Definitions = [] }

let tests: (string * (unit -> unit)) list =
    [ "regeneration: an event whose payload changes re-runs the tasks of its publisher and its consumer, not every task", fun () ->
          let had = refreeze { before with EventContracts = [ event "decimal" ] }
          check (DesignChanges.between before had |> List.exists (fun c -> c.Input = "event")) "a new event is a change"
          let r = (Regeneration.between had { had with EventContracts = [ event "int" ] } plan).Rerun
          check (not r.IsEmpty && r.Length < 4) "the tasks of the two ends re-run, not every task"
      "regeneration: freezing an unchanged design re-runs nothing, whatever the freeze's own id, digest and revision", fun () ->
          let r = Regeneration.between before (refreeze before) plan
          equal [] r.Rerun "rerun"
          equal [] r.Reasons "reasons"
          equal [] r.Redraft "redraft"
          equal [] (Regeneration.between withContract (refreeze withContract) plan).Rerun "with every new input present"
      "regeneration: changing only d.timeout re-runs the tasks on that arrow's ends and carries the rest", fun () ->
          let after = { withArrow with RelationshipDesigns = [ arrow "5000" ] }
          let r = Regeneration.between withArrow after plan
          equal (t [ "T-003" ]) r.Rerun "only the Escalation Worker's task"
          equal [ "T-003 re-runs: relationship changed: timeout on Fares Platform/Escalation Worker -> Weather Vendor" ] (Regeneration.lines r) "the line"
          equal [] r.Redraft "the plan is reused"
      "regeneration: a relationship added, removed or relabelled re-runs both ends' tasks", fun () ->
          equal (t [ "T-003" ]) (Regeneration.between before withArrow plan).Rerun "added"
          equal (t [ "T-003" ]) (Regeneration.between withArrow before plan).Rerun "removed"
          let both = { withArrow with RelationshipDesigns = [ { arrow "2000" with To = api } ] }
          equal (t [ "T-002"; "T-003" ]) (Regeneration.between { withArrow with RelationshipDesigns = [ { arrow "2000" with To = api; Label = "old" } ] } both plan).Rerun "both ends are elements with tasks"
      "regeneration: an allowed edge added or removed re-runs the tasks on either end", fun () ->
          let after = { before with Relationships = [ { From = ElementId api; To = ElementId db } ] }
          equal (t [ "T-001"; "T-002"; "T-004" ]) (rerun after) "Fares API and Bookings DB"
      "regeneration: changing an OpenAPI operation's text re-runs the caller and the server", fun () ->
          let after = { withContract with ApiContractTexts = [ contractText "openapi: 3.0.1" ] }
          let r = Regeneration.between withContract after plan
          equal (t [ "T-002"; "T-003" ]) r.Rerun "caller (Escalation Worker) and server (Fares API)"
          equal [ "api contract" ] (r.Reasons |> List.map (fun x -> x.Input)) "one reason"
      "regeneration: a contract file nobody has an interface in re-runs every task", fun () ->
          let after = { before with ApiContracts = [ "contracts/other.yaml" ]; ApiContractTexts = [ contractText "openapi: 3.0.1" ] }
          equal all (Regeneration.between before after plan).Rerun "unsure means re-run"
      "regeneration: an interface changed re-runs the tasks on its element and both ends", fun () ->
          let after = { withContract with Interfaces = [ ({ iface worker "calls" worker api with Version = "2" }); iface api "serves" worker api ] }
          equal (t [ "T-002"; "T-003" ]) (Regeneration.between withContract after plan).Rerun "rerun"
      "regeneration: changing design tokens re-runs every task", fun () ->
          equal all (rerun { before with DesignTokens = Some "{\"color\":\"red\"}" }) "tokens"
      "regeneration: inputs that name no element re-run every task", fun () ->
          equal all (rerun { before with ProtectedPaths = before.ProtectedPaths @ [ PathPattern.createOrFail "ops/**" ] }) "protected paths"
          equal all (rerun { before with EventVocabulary = "New.Event" :: before.EventVocabulary }) "event vocabulary"
          equal all (rerun { before with Invariants = [ invariant [] ] }) "an unscoped invariant"
          equal all (rerun { before with UiRequired = true }) "ui required"
          equal all (rerun { before with RequirementRisk = (if before.RequirementRisk = Some High then Some Low else Some High) }) "requirement risk"
      "regeneration: an invariant with a scope re-runs the tasks on the elements in it", fun () ->
          equal (t [ "T-002" ]) (rerun { before with Invariants = [ invariant [ api ] ] }) "scoped"
      "regeneration: an element's code areas, risk, reason, gaps, repo or kind re-run the tasks on it", fun () ->
          let one label (f: ElementSpec -> ElementSpec) =
              let r = Regeneration.between before (edit before api f) plan
              equal (t [ "T-002" ]) r.Rerun label
              equal [] r.Redraft $"{label}: the plan is reused"
          one "code areas" (fun e -> { e with CodeAreas = [ PathPattern.createOrFail "src/Api2/**" ] })
          one "risk" (fun e -> { e with Risk = (if e.Risk = High then Low else High) })
          one "why" (fun e -> { e with Why = Some "a new reason" })
          one "gaps" (fun e -> { e with Gaps = [ { Intent = "i"; Missing = "m" } ] })
          one "repo" (fun e -> { e with Repo = Some "Other" })
          one "kind" (fun e -> { e with Kind = Some "container" })
      "regeneration: an element added, or removed, redrafts the plan", fun () ->
          let extra = { elementNamed before api with Id = ElementId "Fares Platform/New Thing"; Name = "New Thing" }
          let added = Regeneration.between before { before with Elements = before.Elements @ [ extra ] } plan
          equal [ "element Fares Platform/New Thing was added" ] added.Redraft "added"
          let removed = Regeneration.between before { before with Elements = before.Elements |> List.filter (fun e -> e.Id <> ElementId api) } plan
          equal [ $"element {api} was removed" ] removed.Redraft "removed"
      "regeneration: a changed element no task covers redraft the plan; one with a task does not", fun () ->
          let lonely = { elementNamed before api with Id = ElementId "Fares Platform/Lonely"; Name = "Lonely" }
          let base' = { before with Elements = before.Elements @ [ lonely ] }
          let changed = edit base' "Fares Platform/Lonely" (fun e -> { e with Why = Some "now it matters" })
          equal [ "element Fares Platform/Lonely changed and no task covers it" ] (Regeneration.between base' changed plan).Redraft "nobody covers it"
          equal [] (Regeneration.between before (edit before api (fun e -> { e with Why = Some "x" })) plan).Redraft "covered"
      "regeneration: an element that only gives context is never a reason to redraft", fun () ->
          let context = { elementNamed before api with Id = ElementId "Ctx"; Name = "Ctx"; InScope = false }
          let base' = { before with Elements = before.Elements @ [ context ] }
          let r = Regeneration.between base' (edit base' "Ctx" (fun e -> { e with Why = Some "x" })) plan
          equal [] r.Redraft "redraft"
          equal [] r.Rerun "rerun"
          equal [] (Regeneration.between before base' plan).Redraft "added"
      "regeneration: another work item, change or set of units redrafts the plan", fun () ->
          check (not (Regeneration.between before { before with WorkItem = Some "W-2" } plan).Redraft.IsEmpty) "work item"
          check (not (Regeneration.between before { before with Change = Some "c" } plan).Redraft.IsEmpty) "change"
          let unit: HandoverUnit = { Id = "U"; Kind = "item"; Order = 1; Jira = None; Requirements = []; Elements = []; InScope = []; Touches = [] }
          check (not (Regeneration.between before { before with Units = [ unit ] } plan).Redraft.IsEmpty) "units"
          check (not (Regeneration.between before { before with Elements = before.Elements |> List.map (fun e -> { e with InScope = false }) } plan).Redraft.IsEmpty) "scope"
      "regeneration: a criterion, spec or check re-runs the tasks on the element it names, or every task when that is unknown", fun () ->
          let withCriterion = { before with AcceptanceCriteria = [ criterion api ] }
          let reworded = { withCriterion with AcceptanceCriteria = [ { criterion api with Text = "Given two bookings" } ] }
          equal (t [ "T-002" ]) (Regeneration.between withCriterion reworded plan).Rerun "criterion"
          let spec: AcceptanceSpec = { Path = "tests/acceptance/fares-api/AC-1.spec.ts"; Hash = "a" }
          let specBase = { withCriterion with AcceptanceSpecs = [ spec ]; LoopSpecs = [] }
          equal (t [ "T-002" ]) (Regeneration.between specBase { specBase with AcceptanceSpecs = [ { spec with Hash = "b" } ] } plan).Rerun "spec, through its criterion"
          equal (t [ "T-002" ]) (Regeneration.between specBase { specBase with LoopSpecs = [ spec.Path ] } plan).Rerun "loop spec"
          equal all (Regeneration.between before { before with AcceptanceSpecs = [ spec ] } plan).Rerun "a spec whose criterion is unknown"
          equal all (rerun { before with AcceptanceCriteria = [ criterion "Nowhere/At All" ] }) "an element that does not exist"
          let checks cases : AcceptanceCheckCriterion = { Criterion = "AC-1"; Spec = "s"; Cases = cases }
          equal (t [ "T-002" ]) (Regeneration.between { withCriterion with AcceptanceChecks = Some [ checks [] ] } { withCriterion with AcceptanceChecks = Some [ checks [ { Index = 0; State = "s"; Test = "t"; Assertions = 1 } ] ] } plan).Rerun "checks"
          equal all (Regeneration.between withCriterion { withCriterion with AcceptanceChecks = Some [] } plan).Rerun "checks appear"
      "regeneration: tests, property tests, dependencies and p specs re-run the tasks on their element", fun () ->
          let map (h: Handover) files : TestMap option =
              Some { Elements = [ { Element = api; Repo = None; FailToPass = files; PassToPass = [] } ]; Unmapped = [] }
          let named path : NamedTest = { Kind = "unit"; Path = path; Command = None; Via = None }
          equal (t [ "T-002" ]) (Regeneration.between { before with Tests = map before [] } { before with Tests = map before [ named "a" ] } plan).Rerun "tests"
          equal all (rerun { before with Tests = map before [] }) "a test map appears"
          let prop: PropertyTest = { Element = api; Property = "idempotent"; Operation = "op"; Key = None; Rel = None; Retries = None; TimeoutMs = None }
          equal (t [ "T-002" ]) (rerun { before with PropertyTests = [ prop ] }) "property test"
          equal (t [ "T-003" ]) (Regeneration.between { before with Dependencies = Some [] } { before with Dependencies = Some [ { Element = ElementId worker; Allows = [ ElementId api ] } ] } plan).Rerun "dependencies: the element whose allow list changed"
          equal all (rerun { before with Dependencies = Some [] }) "an allow list appears"
          let spec: PObserveSpec = { Spec = "S"; Events = [ "E" ]; Elements = [ worker ] }
          equal (t [ "T-003" ]) (rerun { before with PObserve = [ spec ] }) "p spec"
      "regeneration: screens and scenarios re-run the tasks on the element that owns the screen", fun () ->
          let text: UiText = { Path = "p"; Sha256 = "s"; Text = "t" }
          let screen: UiScreen =
              { Screen = api; Component = "C"; File = "f.tsx"; Spec = text; Template = text; Components = []; Previews = []; Holdout = None
                HoldoutCases = []; Planned = []; Machine = None; Paths = []; Overlays = []; ModalComponents = []; MachineFile = None
                MachineInfo = None; Layout = None }
          let base' = { before with Ui = [ screen ] }
          equal (t [ "T-002" ]) (Regeneration.between base' { base' with Ui = [ { screen with Spec = { text with Text = "u" } } ] } plan).Rerun "screen spec"
          equal [] (Regeneration.between base' { base' with Ui = [ { screen with MachineFile = Some "m.ts"; MachineInfo = Some { NoLibrary = false; BaseOwn = [] } } ] } plan).Rerun "what the run decides is not the design"
          equal all (rerun { before with Ui = [ { screen with Screen = "Unknown page" } ] }) "a screen no element owns"
      "regeneration: a changed decision still re-runs the tasks that cover it or touch an element it binds", fun () ->
          let after = { before with Decisions = before.Decisions |> List.map (fun d -> { d with Statement = d.Statement + " More." }) }
          let r = Regeneration.between before after plan
          equal (t [ "T-001"; "T-004" ]) r.Rerun "rerun"
          equal [ DecisionId "D-0042" ] r.Changed "changed"
          equal [ "decision" ] (r.Reasons |> List.map (fun x -> x.Input)) "reason"
      "regeneration: a task that depends on a re-run task is not re-run unless a change reaches it", fun () ->
          equal (t [ "T-001"; "T-004" ]) (rerun (edit before db (fun e -> { e with Risk = (if e.Risk = High then Low else High) }))) "T-002 and T-003 depend on T-001"
      "regeneration: every Handover field is compared or ignored with a reason", fun () ->
          let fields = Microsoft.FSharp.Reflection.FSharpType.GetRecordFields typeof<Handover> |> Array.map (fun f -> f.Name) |> Set.ofArray
          let listed = Set.ofList (DesignChanges.compared @ (DesignChanges.ignored |> List.map fst))
          equal Set.empty (Set.difference fields listed) "a Handover field that is neither compared nor ignored (add it to DesignChanges)"
          equal Set.empty (Set.difference listed fields) "a listed name that is not a Handover field"
          check (DesignChanges.ignored |> List.forall (fun (_, why) -> why <> "")) "each ignored field has a reason"
          equal (DesignChanges.compared.Length + DesignChanges.ignored.Length) listed.Count "no field is listed twice"
      "regeneration: each compared field reaches the comparison (a change in it re-runs a task)", fun () ->
          // One edit per field that a plain edit can reach; the others are covered by the tests above. A field whose comparison is missing fails here.
          let spec: UiText = { Path = "p"; Sha256 = "s"; Text = "t" }
          let edits: (string * Handover) list =
              [ "ProtectedPaths", { before with ProtectedPaths = [ PathPattern.createOrFail "x/**" ] }
                "EventVocabulary", { before with EventVocabulary = [ "E" ] }
                "DesignTokens", { before with DesignTokens = Some "{}" }
                "References", { before with References = [ { Key = "k"; Kind = "legacy"; Map = None } ] }
                "Contracts", { before with Contracts = [ { Agent = "a"; Policy = "p"; Hash = "h" } ] }
                "Uncovered", { before with Uncovered = [ "agent" ] }
                "Entities", { before with Entities = [ { Id = "p/E"; Pack = "p"; Name = "E"; Version = 1; Fields = [] } ] }
                "ScenarioSkipped", { before with ScenarioSkipped = [ "s", "r" ] }
                "RequirementDataClass", { before with RequirementDataClass = Some "regulated" }
                "UiUnchecked", { before with UiUnchecked = [ api ] }
                "ApiContractTexts", { before with ApiContractTexts = [ spec ] } ]
          for name, after in edits do
              check (not (rerun after).IsEmpty) $"{name}: a change re-runs something"
      "regeneration: a regeneration file from an earlier Factory still loads, and lines name the reason per task", fun () ->
          let r = Regeneration.between withArrow { withArrow with RelationshipDesigns = [ arrow "9" ] } plan
          equal 1 r.Reasons.Length "one reason"
          equal (t [ "T-003" ]) r.Reasons.Head.Tasks "its tasks"
          check (Core.RedraftReasons(before, before, "not json").Length = 0) "an unreadable earlier plan is the validator's to report" ]
