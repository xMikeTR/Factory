namespace Factory.Core

// ---------- identifiers ----------

type TaskId =
    | TaskId of string
    member this.Value = let (TaskId v) = this in v

type ElementId =
    | ElementId of string
    member this.Value = let (ElementId v) = this in v

type DecisionId =
    | DecisionId of string
    member this.Value = let (DecisionId v) = this in v

type ModelTier =
    | Frontier
    | Standard
    | Small

type RiskLevel =
    | Low
    | Medium
    | High

// ---------- handover package (System 1 -> System 2 contract) ----------

/// A C4 element as System 2 sees it: where its code lives and how risky it is to change.
/// An open model gap on an element (elements.json `gaps`): intent the design grammar cannot express yet, which the builder must still honour.
type ElementGap = { Intent: string; Missing: string }

/// CodeAreas and Risk come from the element's d.* properties in the model.
type ElementSpec =
    { Id: ElementId
      Name: string
      CodeAreas: PathPattern list
      Risk: RiskLevel
      /// False for an element the item handover carries as context only: known to drift and relationships,
      /// never linked by a task and never written. True for every element of a design handover.
      InScope: bool
      /// The repo the element's code lives in (designc `d.repo`, elements.json `repo`); None when the design declares no repos.
      Repo: string option
      /// The design rationale (elements.json `why`, free text); None when the designer wrote none. Shown to the builder.
      Why: string option
      /// Open model gaps (elements.json `gaps`); empty when none. Shown to the builder as must-hold intent.
      Gaps: ElementGap list
      /// The model's element kind (elements.json `kind`: person, softwareSystem, container, component); None for a handover that does not carry it.
      Kind: string option }

/// designc's hash16: two FNV-1a passes over the UTF-16 units, 16 hex. Fingerprints frozen files and names checks.
[<RequireQualifiedAccess>]
module Hash16 =
    let private fnv (s: string) (seed: uint32) =
        let mutable h = seed
        for c in s do
            h <- (h ^^^ uint32 c) * 16777619u
        h.ToString("x8")

    let compute (s: string) = fnv s 2166136261u + fnv s 2654435769u

/// CheckId: designc records/1's id, given ({id, run}) or derived from the command: chk- + the first 8 hex of hash16(trimmed run).
type DecisionCheck = { Kind: string; Run: string; CheckId: string }

[<RequireQualifiedAccess>]
module DecisionCheck =
    let idOf (run: string) = "chk-" + (Hash16.compute (run.Trim())).Substring(0, 8)

    let create (kind: string) (run: string) (id: string option) =
        { Kind = kind; Run = run; CheckId = id |> Option.defaultWith (fun () -> idOf run) }

type BoundDecision =
    { Id: DecisionId
      Statement: string
      Binds: ElementId list
      Checks: DecisionCheck list }

/// A field of an event payload (designc events.json, designc.handover.events/1), named exactly as the pack names it.
/// `Primitive` is a domain primitive (string, int, decimal, bool, date, datetime, money, percent, id), `Ref` an aggregate id by
/// aggregate name, `OneOf` a closed set of string values in declared order, `Object` a value object named in the event's definitions.
type EventFieldKind =
    | Primitive of string
    | Ref of string
    | OneOf of string list
    | Object of string

type EventField = { FieldName: string; Kind: EventFieldKind }

/// A value object an event payload reaches.
type EventDefinition = { DefinitionName: string; DefinitionFields: EventField list }

/// One event on an in-scope arrow, its payload fully resolved (handover.yaml `events`). `Version` is the designc interface version
/// both ends share. Publishers and consumers are elements.json ids.
type EventContract =
    { Pack: string
      EventName: string
      EventVersion: string
      Publishers: string list
      Consumers: string list
      EventFields: EventField list
      Definitions: EventDefinition list }

/// One drawn arrow's design values (handover.yaml `relationships`, designc.handover.relationships/1): the ends are elements.json ids
/// as drawn (not lifted to code owners; either end may be external), `Label` is the arrow's description ("" when it has none), and
/// `Properties` are its carried `d.*` values as (name, JSON text of the value), in file order: `"backoff"`, `3`, `["Quote"]`.
/// Only what the design declares; nothing is defaulted. Several arrows between one pair are separate entries.
/// Declared before `Relationship` so a `{ From = ..; To = .. }` literal still infers `Relationship`.
type RelationshipDesign =
    { From: string
      To: string
      Label: string
      Properties: (string * string) list }

/// A modelled dependency: `From` may call or reference `To`. Anything else crossing between two elements'
/// code areas is a fitness violation. Directed.
type Relationship = { From: ElementId; To: ElementId }

/// A generated acceptance spec frozen into the handover (`tests/acceptance/<element>/<AC-id>.spec.ts`),
/// with the hash Designc recorded for its text.
type AcceptanceSpec = { Path: string; Hash: string }

/// A frozen acceptance criterion (handover `acceptance/<id>.yaml`): `Element` is the element it is about,
/// as Designc wrote it (a name or a `System/Container` path); `Text` is the frozen file.
type AcceptanceCriterion = { Id: string; Element: string; Text: string }

/// A read-only reference (handover.yaml `references`): the legacy app being replaced. The handover names it by key
/// and kind only; the path comes from whoever runs the build, so the handover is machine-independent.
/// `Map` is the frozen code-map file inside the handover (designc >= 1cb376c), when designc extracted one.
type Reference = { Key: string; Kind: string; Map: string option }

/// A compiled agent contract (handover.yaml `contracts.agents`): the design agent it governs, the frozen policy
/// file inside the handover and that file's hash16. The policy is whatever the team's compiler produced; S2 does not read it here.
type AgentContract = { Agent: string; Policy: string; Hash: string }

/// A text file the handover carries for a UI screen (`ui.json` names it with its sha256): kept in the record because the run needs
/// the text after the handover directory is gone.
/// Any frozen text (UI spec, OpenAPI contract), not only UI.
type UiText = { Path: string; Sha256: string; Text: string }

/// A holdout acceptance case, named by hash only (handover `ui.json` `holdout_cases`). The case itself never reaches the Factory's run.
type UiHoldoutCase = { Criterion: string; Case: int; State: string; Sha256: string }

/// One step of a test path of a screen's state machine (`ui.json` `paths[].steps[]`). `On` is the spec's own trigger as JSON text:
/// `{"event": "..."}`, or `{"click"|"fill"|"select": {"role": ..., "name": ...}}`.
type UiPathStep = { From: string; Event: string; On: string; To: string }

/// One test path of a screen (`ui.json` `paths[]`, designc docs/ui-state-graph.md): the steps from the initial state to `Target`.
type UiPath = { Steps: UiPathStep list; Target: string }

/// What the run decided about a page's machine on the base branch (`UiMachineFile.decide`), kept as data so no later step reads a reason text.
/// `NoLibrary`: the repo has no `xstate` or `@xstate/react`, so the page gets no generated file and is told to build the behaviour with what the repo uses.
/// `BaseOwn`: the repo files that already built their own machine on the base branch; a page may import those (they are not its doing).
type UiMachineInfo = { NoLibrary: bool; BaseOwn: string list }

/// A popup's layout from `ui.json` (`layout`): `File` is the planned file, `Shared` whether designc planned it as a file other popups may share.
/// `Place` and `MovedFrom` are the run's decision (`ui-layout.json`, `UiLayout.decide`), set when the handover is loaded: None for a run without that file.
type UiLayoutPlan = { File: string; Shared: bool; Place: string option; MovedFrom: string option }

/// One bound UI screen of a handover (`ui.json`). `Component` and `File` are read from the spec. `Previews` is (path under
/// `ui/previews/<screen>/`, sha256); `Holdout` is the holdout sample's sha256, never its content.
type UiScreen =
    { Screen: string
      Component: string
      File: string
      Spec: UiText
      Template: UiText
      Components: UiText list
      Previews: (string * string) list
      Holdout: string option
      HoldoutCases: UiHoldoutCase list
      /// Names of this screen's components that `ui.json` marks `status: "planned"` (the component did not exist at the freeze); empty for a handover that marks none.
      Planned: string list
      /// The screen's XState v5 machine as JSON text (`ui.json` `machine`); None for a handover frozen before designc wrote it.
      Machine: string option
      /// The screen's test paths (`ui.json` `paths`); empty when the handover has none.
      Paths: UiPath list
      /// Screens of new-style overlays this page hosts (`ui.json` `overlays`, designc docs/ui-state-graph.md "Overlays"); empty for a page without them.
      /// For such a page `Machine` is the combined page + overlay machine and path steps carry `page|overlay` pair states.
      Overlays: string list
      /// Copies of the pack manifests that provide modal behaviour for this popup (`ui.json` `modal.components`, designc docs/ui-state-graph.md);
      /// empty when the popup is not modal, when only a template provides it, or for a handover frozen before designc wrote the field.
      ModalComponents: UiText list
      /// Repo path of the machine file the Factory generates for this page (`UiMachineFile`), when the run decided to give it one. Not part of the
      /// frozen handover: read from the run's own decision (`ui-machine.json`) when the handover is loaded, so None for any handover read without it.
      MachineFile: string option
      /// What the run's decision (`ui-machine.json`) recorded about this page's machine: None for a run without that file (an older run).
      MachineInfo: UiMachineInfo option
      /// The popup's planned layout (`ui.json` `layout`); None for a page, or a handover frozen before designc wrote it. `File` above is unchanged by it.
      Layout: UiLayoutPlan option }

/// Screens that are new-style overlays are rendered by their host page (as components, in its file or in files beside it), never as pages of their own.
[<RequireQualifiedAccess>]
module UiOverlay =
    let names (screens: UiScreen list) : Set<string> = screens |> List.collect (fun s -> s.Overlays) |> Set.ofList
    let isOverlay (screens: UiScreen list) (s: UiScreen) = Set.contains s.Screen (names screens)
    /// The screens that are pages: everything except new-style overlay screens.
    let pages (screens: UiScreen list) : UiScreen list = screens |> List.filter (fun s -> not (isOverlay screens s))

/// One test a handover names (`tests.json`, designc.handover.tests/1). `Command` is None for a test designc lists but cannot run.
type NamedTest = { Kind: string; Path: string; Command: string option; Via: string option }

/// The tests designc mapped to one element: the ones that must turn green (acceptance, the ui page test) and the existing ones that must stay green.
type ElementTests = { Element: string; Repo: string option; FailToPass: NamedTest list; PassToPass: NamedTest list }

/// handover.yaml `tests`: per element, plus the elements with code and no covering test (element, reason).
type TestMap = { Elements: ElementTests list; Unmapped: (string * string) list }

/// A scenario test of one screen (`scenarios.json`, designc.handover.scenarios/1). `Examples` is (index, title); `Operation` is
/// (operationId, method, path) of the request the test waits for; None for a scenario that only checks what the screen shows.
type ScenarioRef = { Id: string; Operation: (string * string * string) option; Examples: (int * string) list }

/// The generated scenario test of one screen: `Test` is designc's text, run as written and never regenerated.
type ScenarioScreen = { Screen: string; Component: string; Test: UiText; Scenarios: ScenarioRef list }

/// The request an API scenario example sends (designc scenarios/3). `Body` is canonical JSON text; `Path` maps each path parameter to its value.
type ApiRequest = { Body: string option; Path: (string * string) list; Query: (string * string) list }

/// One example of an API scenario (scenarios/2 `api`): `Given` seeds rows and `Then` expects rows, both keyed by qualified entity
/// (`pack/Aggregate`) with each row as JSON object text, in the handover's order. `Request` is None under scenarios/2, or when a /3 example has none.
type ApiExample =
    { Index: int
      Title: string
      Given: (string * string list) list
      Then: (string * string list) list
      Request: ApiRequest option }

/// An API scenario: one operation exercised by its examples. `Path`/`Sha256` name the scenario YAML designc froze.
type ApiScenario =
    { Id: string
      Path: string
      Sha256: string
      OperationId: string
      Method: string
      OpPath: string
      Examples: ApiExample list }

/// A design entity (scenarios/2 `entities`): `Id` is `pack/Name`; `Fields` is (name, type).
type EntityDef = { Id: string; Pack: string; Name: string; Version: int; Fields: (string * string) list }

/// One end of a typed relationship, from designc's elements/3 `interfaces` (operations carry method/path/file, events carry neither).
type ElementInterface =
    { Element: string
      Role: string
      From: string
      To: string
      Kind: string
      Id: string
      Method: string option
      Path: string option
      File: string option
      Version: string }

/// How hard a model-owned taste rule is judged: a new `Hard` finding fails the gate, a `Soft` one is advisory.
type InvariantSeverity = Hard | Soft

/// The closed menu of rule kinds a model invariant can name (designc invariants.json). A new kind is a code change here and in `Invariants`.
type InvariantRule = StructuredLogging

/// A taste rule the design owns (handover.yaml `invariants`, designc.handover.invariants/1). `Scope` holds element ids; empty means all code.
type ModelInvariant =
    { Id: string
      Severity: InvariantSeverity
      Why: string
      Fix: string
      Scope: ElementId list
      Rule: InvariantRule }

/// One design element and the elements it may depend on (designc dependencies.json, lifted to the code-backed elements).
type ElementAllows = { Element: ElementId; Allows: ElementId list }

/// A design property the code is asked to prove (handover.yaml `property_tests`, designc >= PR #61): the element, the property
/// (`idempotent`), the HTTP operation it serves (OpenAPI operationId) and, for idempotent, the request header that carries the key
/// (`key`, absent when the design names none). The Factory generates a test from it; it never authors one with a model.
/// `retry` and `timeout` (designc Slice 3a) are about a call the element makes: `Rel` is that arrow's two ends (elements.json ids as
/// drawn), `Retries` the declared retries after the first attempt (`retry`) and `TimeoutMs` the declared timeout in ms (`timeout`).
type PropertyTest =
    { Element: string
      Property: string
      Operation: string
      Key: string option
      Rel: (string * string) option
      Retries: int option
      TimeoutMs: int option }

/// One unit of a change handover (handover.yaml `units`): a requirement or a work item, built in `Order`. `Elements` are the
/// design elements the unit is about, `InScope` the ones it may build, `Touches` the nodes it edits (from its landing changes).
/// Element entries are element ids or names.
type HandoverUnit =
    { Id: string
      /// "requirement" or "item".
      Kind: string
      Order: int
      /// The item's `jira:`, or the requirement id when it is a Jira key.
      Jira: string option
      Requirements: string list
      Elements: string list
      InScope: string list
      Touches: string list }

/// One P spec monitor the built code's logs must satisfy (handover.yaml `pobserve`): the events the design says the code logs, and the elements that log them.
type PObserveSpec =
    { Spec: string
      Events: string list
      Elements: string list }

/// One case of an acceptance criterion in designc's frozen acceptance-checks file. `Assertions` 0 means the check was not written (a skipped test).
type AcceptanceCheckCase =
    { Index: int
      State: string
      /// The exact test title in the generated spec.
      Test: string
      Assertions: int }

/// One criterion's cases as designc recorded them (`acceptance-checks.json`).
type AcceptanceCheckCriterion =
    { Criterion: string
      /// Path of the generated spec.
      Spec: string
      Cases: AcceptanceCheckCase list }

type Handover =
    { Id: string
      Digest: string
      Elements: ElementSpec list
      Decisions: BoundDecision list
      /// Paths no task may write: the registry, CI config, verify scripts, etc.
      ProtectedPaths: PathPattern list
      /// P event names that code must log (the logging contract PObserve checks).
      EventVocabulary: string list
      /// The model's relationships between elements; empty for a handover frozen before they were carried.
      Relationships: Relationship list
      /// The frozen acceptance specs; empty for a handover frozen before specs were generated.
      AcceptanceSpecs: AcceptanceSpec list
      /// The work item an item handover was frozen for (handover.yaml `work_item`); None for a design handover.
      WorkItem: string option
      /// The frozen design-tokens/tokens.json text (handover.yaml `tokens`); None when the design has none.
      DesignTokens: string option
      /// The design revision (`r-...`) an item handover was frozen at (handover.yaml `design_version`).
      DesignVersion: string option
      /// The frozen acceptance criteria (handover.yaml `acceptance`); empty when the handover lists none.
      AcceptanceCriteria: AcceptanceCriterion list
      /// The acceptance specs the agent's own loop runs (handover.yaml `loop_specs`): a subset of AcceptanceSpecs;
      /// the full suite runs at merge. Empty when the handover names none.
      LoopSpecs: string list
      /// Read-only references the build may read for parity and never writes; empty when the handover names none.
      References: Reference list
      /// Compiled contracts for the design's agents (handover.yaml `contracts`); empty when the handover has none.
      Contracts: AgentContract list
      /// Design agents (agents.json) that act on their own and have no compiled contract; empty when none, or when the handover lists no agents.
      Uncovered: string list
      /// The OpenAPI contract files the handover pins (handover.yaml `contracts_api`); empty when it pins none.
      ApiContracts: string list
      /// Risk the requirement declares (handover.yaml `requirementRisk`, critical reads as high); None when absent or unknown.
      RequirementRisk: RiskLevel option
      /// Data class the requirement declares (`requirementDataClass`: public|internal|regulated); None when absent or unknown.
      RequirementDataClass: string option
      /// The bound UI screens (handover.yaml `ui`); empty when the handover has none, and for a handover JSON frozen before they were carried.
      Ui: UiScreen list
      /// The test map (handover.yaml `tests`); None when the handover has none, and for a handover JSON frozen before it was carried.
      Tests: TestMap option
      /// The generated scenario tests (handover.yaml `scenario_tests`); empty when the handover has none.
      ScenarioTests: ScenarioScreen list
      /// Scenarios designc did not generate a test for (scenario, reason); empty when none.
      ScenarioSkipped: (string * string) list
      /// Every interface of every element (elements/3), in file order; empty for /1 and /2 and for older handover JSON.
      Interfaces: ElementInterface list
      /// The frozen text of each `contracts_api` file, sorted by path; empty when the handover pins none.
      ApiContractTexts: UiText list
      /// The allow list (handover.yaml `dependencies`, designc.handover.dependencies/1); None when the handover has no dependencies.json.
      Dependencies: ElementAllows list option
      /// API scenarios with their given/then rows (scenarios/2); empty when the handover has none.
      ApiScenarios: ApiScenario list
      /// Entities the API scenarios' rows are keyed by (scenarios/2); empty when none.
      Entities: EntityDef list
      /// Property proofs to generate and run (handover.yaml `property_tests`); empty when the handover has none, and for older handover JSON.
      PropertyTests: PropertyTest list
      /// The change this handover sends (handover.yaml `change`); the code branch is `change/<name>`. None for a one-item or design handover.
      Change: string option
      /// The change's units in build order (handover.yaml `units`); empty for a one-item or design handover, where `WorkItem` is the one unit.
      Units: HandoverUnit list
      /// In-scope UI elements (ids as in elements.json) that have no screen in ui.json (handover.yaml `ui_unchecked`); empty when absent.
      UiUnchecked: string list
      /// The registry requires UI (handover.yaml `ui_required: true`); false when absent.
      UiRequired: bool
      /// The P specs to check against the run's logs (handover.yaml `pobserve`); empty when absent, and for older handover JSON.
      PObserve: PObserveSpec list
      /// Which cases of each UI criterion have a check of their own (handover.yaml `acceptance_checks`). None when the key is absent:
      /// unknown, not zero (every older handover, and older handover JSON).
      AcceptanceChecks: AcceptanceCheckCriterion list option
      /// The design's taste rules (handover.yaml `invariants`); empty when the handover has none, and for older handover JSON.
      Invariants: ModelInvariant list
      /// What the design decided on each arrow (handover.yaml `relationships`): retry, timeout, delivery, ...; empty when the handover has
      /// no relationships.json, and for older handover JSON. Briefs only: `Relationships` (the allowed edges) is unchanged by it.
      RelationshipDesigns: RelationshipDesign list
      /// The events on in-scope arrows with resolved payloads (handover.yaml `events`); empty when the handover has no events.json, and for
      /// older handover JSON. Generation of the shared publisher and consumer types reads it; the allowed edges are unchanged by it.
      EventContracts: EventContract list }

// ---------- plan (planner agent output, validated before anything runs) ----------

type AutoVerifyKind =
    /// Holds regardless of shared state (status codes, schema validity, pure tests).
    | Invariant
    /// Creates its own state and asserts only on it; must clean up.
    | SelfSeeded

type AutomatedVerify =
    { Name: string
      Kind: AutoVerifyKind
      Run: string
      Cleanup: string option
      TimeoutSeconds: int }

type ManualVerify = { Name: string; Instructions: string }

type VerifyEntry =
    | Automated of AutomatedVerify
    | Manual of ManualVerify

    member this.Name =
        match this with
        | Automated a -> a.Name
        | Manual m -> m.Name

type PlannedTask =
    { Id: TaskId
      Title: string
      Instructions: string
      Elements: ElementId list
      /// Production paths: only the Implementer writes here.
      Writes: PathPattern list
      /// Test paths: only the TestAuthor writes here. Disjoint from Writes.
      TestWrites: PathPattern list
      DependsOn: TaskId list
      Covers: DecisionId list
      Verify: VerifyEntry list
      /// The handover unit (HandoverUnit.Id) this task builds; None unless the handover has units. Set by Units.assign when the plan is validated.
      Unit: string option }

type Plan =
    { HandoverId: string
      HandoverDigest: string
      Tasks: PlannedTask list }
