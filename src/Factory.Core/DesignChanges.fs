namespace Factory.Core

open System

/// One thing in the design that is different between two freezes of a handover. `Input` names the kind of thing, `Id` says which one
/// and how it changed (shown to the person), `Elements` are the design elements it is about. None means it cannot be tied to
/// elements, so every task is affected: a change whose owner the code could not work out is never carried (Slice 2, rule 1).
type DesignChange = { Input: string; Id: string; Elements: ElementId list option }

/// Compares two freezes of one design, field by field, into `DesignChange`s. Pure. Every field of `Handover` is either compared here
/// or listed in `ignored` with its reason; a test reflects over the record so a new field cannot be forgotten (see `compared`).
[<RequireQualifiedAccess>]
module DesignChanges =

    /// Handover fields no change is taken from, with the reason. `Decisions` is compared by `Regeneration` itself (covers and binds).
    let ignored =
        [ "Id", "names this freeze; every freeze has a new one"
          "Digest", "fingerprints this freeze; the fields it covers are compared one by one"
          "DesignVersion", "the design revision of this freeze; what changed in it shows in the fields compared"
          "Decisions", "compared by Regeneration: a task that covers one re-runs too" ]

    /// Handover fields compared here. Listed by hand: the reflection test checks the list against the record.
    let compared =
        [ "Elements"; "ProtectedPaths"; "EventVocabulary"; "Relationships"; "AcceptanceSpecs"; "WorkItem"; "DesignTokens"
          "AcceptanceCriteria"; "LoopSpecs"; "References"; "Contracts"; "Uncovered"; "ApiContracts"; "RequirementRisk"
          "RequirementDataClass"; "Ui"; "Tests"; "ScenarioTests"; "ScenarioSkipped"; "Interfaces"; "ApiContractTexts"
          "Dependencies"; "ApiScenarios"; "Entities"; "PropertyTests"; "Change"; "Units"; "UiUnchecked"; "UiRequired"
          "PObserve"; "AcceptanceChecks"; "Invariants"; "RelationshipDesigns"; "EventContracts" ]

    let private change input id elements = { Input = input; Id = id; Elements = elements }

    /// The keys whose values differ between the two lists, each with its before and after group (either may be empty), in key order.
    /// Grouping keeps several entries under one key (two arrows between one pair) as one value, in file order.
    let private diffBy (key: 'a -> string) (before: 'a list) (after: 'a list) : (string * 'a list * 'a list) list =
        let group xs = xs |> List.groupBy key |> Map.ofList
        let b, a = group before, group after
        Set.union (Set.ofSeq b.Keys) (Set.ofSeq a.Keys)
        |> Set.toList
        |> List.choose (fun k ->
            let x, y = Map.tryFind k b |> Option.defaultValue [], Map.tryFind k a |> Option.defaultValue []
            if x = y then None else Some(k, x, y))

    /// Names in exactly one of the two lists.
    let private oneSided (before: string list) (after: string list) =
        let b, a = Set.ofList before, Set.ofList after
        Set.union (Set.difference b a) (Set.difference a b) |> Set.toList

    /// A whole-design input: a change anywhere in it re-runs every task.
    let private whole name (before: 'a) (after: 'a) = if before = after then [] else [ change name name None ]

    /// The elements both freezes know, by id; an element named by id, by name or by a parent path resolves here.
    let private resolve (els: ElementSpec list) (name: string) : ElementId list option =
        let exact = els |> List.filter (fun e -> e.Id.Value = name || e.Name = name)
        let hits = if exact.IsEmpty then els |> List.filter (fun e -> RelationshipBrief.related e.Id.Value name) else exact
        if hits.IsEmpty then None else Some(hits |> List.map (fun e -> e.Id))

    /// Every name must resolve; one that does not makes the whole change untied.
    let private resolveAll (els: ElementSpec list) (names: string list) : ElementId list option =
        let found = names |> List.map (resolve els)
        if found |> List.exists Option.isNone then None else Some(found |> List.collect (Option.defaultValue []) |> List.distinct)

    /// The ends of an arrow or interface as drawn: either may be external or a part of an element, so they are kept as written and
    /// a task matches by `RelationshipBrief.related`.
    let private ends (names: string list) : ElementId list option =
        Some(names |> List.filter (fun n -> n <> "") |> List.distinct |> List.map ElementId)

    // ---------- scope and elements ----------

    let private needsCode (e: ElementSpec) = e.InScope && not e.CodeAreas.IsEmpty

    let private fieldsChanged (b: ElementSpec) (a: ElementSpec) =
        [ "name", b.Name <> a.Name
          "code areas", b.CodeAreas <> a.CodeAreas
          "risk", b.Risk <> a.Risk
          "scope", b.InScope <> a.InScope
          "repo", b.Repo <> a.Repo
          "why", b.Why <> a.Why
          "gaps", b.Gaps <> a.Gaps
          "kind", b.Kind <> a.Kind ]
        |> List.filter snd
        |> List.map fst

    let private fieldsText (b: ElementSpec) (a: ElementSpec) = String.concat ", " (fieldsChanged b a)

    let private elementChange (k: string, b: ElementSpec list, a: ElementSpec list) =
        let id =
            match b, a with
            | [], _ -> $"{k} added"
            | _, [] -> $"{k} removed"
            | [ x ], [ y ] -> $"{k} ({fieldsText x y} changed)"
            | _ -> $"{k} listed more than once"
        change "element" id (Some [ ElementId k ])

    /// Why the old plan cannot be reused whatever it says: the work item or scope is not the same, or an element that needs code was
    /// added or removed (removing code is work no old task describes).
    let redraftReasons (b: Handover) (a: Handover) : string list =
        let scope =
            [ "the work item is not the same as the earlier run's", b.WorkItem <> a.WorkItem
              "the change is not the same as the earlier run's", b.Change <> a.Change
              "the change's units are not the same as the earlier run's", b.Units <> a.Units ]
            |> List.filter snd
            |> List.map fst
        let elementReason (k: string, x: ElementSpec list, y: ElementSpec list) =
            match x, y with
            | [], [ e ] when needsCode e -> [ $"element {k} was added" ]
            | [ e ], [] when needsCode e -> [ $"element {k} was removed" ]
            | [ p ], [ q ] when p.InScope <> q.InScope -> [ $"element {k} moved in or out of scope" ]
            | _ -> []
        scope @ (diffBy (fun (e: ElementSpec) -> e.Id.Value) b.Elements a.Elements |> List.collect elementReason)

    /// Elements that changed and need code, with no task on them in the old plan: nobody was asked to rebuild them.
    let uncoveredChanged (b: Handover) (a: Handover) (taskElements: ElementId list) : string list =
        let covered (id: string) = taskElements |> List.exists (fun t -> RelationshipBrief.related t.Value id)
        diffBy (fun (e: ElementSpec) -> e.Id.Value) b.Elements a.Elements
        |> List.choose (fun (k, x, y) ->
            match x, y with
            | [ p ], [ q ] when (needsCode p || needsCode q) && not (covered k) -> Some $"element {k} changed and no task covers it"
            | _ -> None)

    let private elementChanges (b: Handover) (a: Handover) =
        diffBy (fun (e: ElementSpec) -> e.Id.Value) b.Elements a.Elements |> List.map elementChange

    // ---------- arrows and interfaces ----------

    let private pair (from: string) (to': string) = $"{from} -> {to'}"

    let private relationshipChanges (b: Handover) (a: Handover) =
        diffBy (fun (r: Relationship) -> pair r.From.Value r.To.Value) b.Relationships a.Relationships
        |> List.map (fun (k, x, y) ->
            let named = (x @ y) |> List.collect (fun r -> [ r.From.Value; r.To.Value ])
            change "allowed edge" (if y.IsEmpty then $"{k} removed" else if x.IsEmpty then $"{k} added" else $"{k} changed") (ends named))

    let private shown (name: string) = if name.StartsWith("d.", StringComparison.Ordinal) then name.Substring 2 else name

    /// What differs on one pair of elements: the properties whose value changed, appeared or went; the label; else the arrows themselves.
    let private designDetail (x: RelationshipDesign list) (y: RelationshipDesign list) =
        let props l = l |> List.collect (fun (d: RelationshipDesign) -> d.Properties) |> Map.ofList
        let bp, ap = props x, props y
        let names =
            Set.union (Set.ofSeq bp.Keys) (Set.ofSeq ap.Keys)
            |> Set.filter (fun n -> Map.tryFind n bp <> Map.tryFind n ap)
            |> Set.toList
            |> List.map shown
        let label = if (x |> List.map (fun d -> d.Label)) <> (y |> List.map (fun d -> d.Label)) then [ "label" ] else []
        match names @ label with
        | [] -> "arrows"
        | found -> String.Join(", ", found)

    let private relationshipDesignChanges (b: Handover) (a: Handover) =
        diffBy (fun (r: RelationshipDesign) -> pair r.From r.To) b.RelationshipDesigns a.RelationshipDesigns
        |> List.map (fun (k, x, y) ->
            let named = (x @ y) |> List.collect (fun r -> [ r.From; r.To ])
            change "relationship" $"{designDetail x y} on {k}" (ends named))

    /// An event's resolved payload (designc events.json): a change re-runs the tasks of every publisher and consumer, before or after.
    let private eventChanges (b: Handover) (a: Handover) =
        diffBy (fun (e: EventContract) -> $"{e.Pack}/{e.EventName}") b.EventContracts a.EventContracts
        |> List.map (fun (k, x, y) -> change "event" $"{k} payload" (ends ((x @ y) |> List.collect (fun e -> e.Publishers @ e.Consumers))))

    let private interfaceChanges (b: Handover) (a: Handover) =
        diffBy (fun (i: ElementInterface) -> $"{i.Element}|{i.Role}|{i.Id}") b.Interfaces a.Interfaces
        |> List.map (fun (_, x, y) ->
            let all = x @ y
            let i = List.head all
            let named = all |> List.collect (fun i -> [ i.Element; i.From; i.To ])
            change "interface" $"{i.Id} ({i.Role}) on {i.Element}" (ends named))

    /// A contract file changed or was pinned or dropped: the elements with an interface in it (either freeze), else every task.
    let private contractChanges (b: Handover) (a: Handover) =
        let texts = diffBy (fun (t: UiText) -> t.Path) b.ApiContractTexts a.ApiContractTexts |> List.map (fun (k, _, _) -> k)
        let paths = (texts @ oneSided b.ApiContracts a.ApiContracts) |> List.distinct |> List.sort
        let interfaces = b.Interfaces @ a.Interfaces
        paths
        |> List.map (fun path ->
            let named = interfaces |> List.filter (fun i -> i.File = Some path) |> List.collect (fun i -> [ i.Element; i.From; i.To ])
            change "api contract" path (if named.IsEmpty then None else ends named))

    // ---------- things that name an element ----------

    /// The criterion a generated spec belongs to: `tests/acceptance/<element>/<AC-id>.spec.ts` (or `.holdout-n.spec.ts`).
    let private specCriterion (path: string) =
        let file = path.Substring(path.LastIndexOf('/') + 1)
        let dot = file.IndexOf('.')
        if dot < 0 then file else file.Substring(0, dot)

    let private criterionElement (els: ElementSpec list) (criteria: AcceptanceCriterion list) (id: string) =
        criteria |> List.tryFind (fun c -> c.Id = id) |> Option.bind (fun c -> resolve els c.Element)

    let private specChange els criteria input (path: string) =
        change input path (criterionElement els criteria (specCriterion path))

    let private criteriaChanges els (b: Handover) (a: Handover) =
        diffBy (fun (c: AcceptanceCriterion) -> c.Id) b.AcceptanceCriteria a.AcceptanceCriteria
        |> List.map (fun (k, x, y) -> change "acceptance criterion" k (resolveAll els ((x @ y) |> List.map (fun c -> c.Element))))

    let private specChanges els criteria (b: Handover) (a: Handover) =
        let specs = diffBy (fun (s: AcceptanceSpec) -> s.Path) b.AcceptanceSpecs a.AcceptanceSpecs |> List.map (fun (k, _, _) -> k)
        (specs |> List.map (specChange els criteria "acceptance spec"))
        @ (oneSided b.LoopSpecs a.LoopSpecs |> List.map (specChange els criteria "loop spec"))

    let private checkChanges els criteria (b: Handover) (a: Handover) =
        match b.AcceptanceChecks, a.AcceptanceChecks with
        | None, None -> []
        | Some x, Some y ->
            diffBy (fun (c: AcceptanceCheckCriterion) -> c.Criterion) x y
            |> List.map (fun (k, _, _) -> change "acceptance check" k (criterionElement els criteria k))
        | _ -> [ change "acceptance checks" "acceptance checks" None ]

    /// Screens are named by the element that owns them; a name that is no element ties to nothing, so everything re-runs.
    let private plainScreen (s: UiScreen) =
        { s with MachineFile = None; MachineInfo = None; Layout = s.Layout |> Option.map (fun l -> { l with Place = None; MovedFrom = None }) }

    let private screenChanges els (b: Handover) (a: Handover) =
        let ui = diffBy (fun (s: UiScreen) -> s.Screen) (b.Ui |> List.map plainScreen) (a.Ui |> List.map plainScreen)
        let scenarios = diffBy (fun (s: ScenarioScreen) -> s.Screen) b.ScenarioTests a.ScenarioTests
        (ui |> List.map (fun (k, _, _) -> change "screen" k (resolve els k)))
        @ (scenarios |> List.map (fun (k, _, _) -> change "screen scenarios" k (resolve els k)))

    let private testChanges els (b: Handover) (a: Handover) =
        match b.Tests, a.Tests with
        | None, None -> []
        | Some x, Some y ->
            let mapped = diffBy (fun (e: ElementTests) -> e.Element) x.Elements y.Elements |> List.map (fun (k, _, _) -> k)
            let unmapped = diffBy fst x.Unmapped y.Unmapped |> List.map (fun (k, _, _) -> k)
            (mapped @ unmapped) |> List.distinct |> List.map (fun k -> change "tests" k (resolve els k))
        | _ -> [ change "tests" "tests" None ]

    let private dependencyChanges (b: Handover) (a: Handover) =
        match b.Dependencies, a.Dependencies with
        | None, None -> []
        | Some x, Some y -> diffBy (fun (e: ElementAllows) -> e.Element.Value) x y |> List.map (fun (k, _, _) -> change "dependencies" k (Some [ ElementId k ]))
        | _ -> [ change "dependencies" "dependencies" None ]

    let private propertyChanges els (b: Handover) (a: Handover) =
        diffBy (fun (p: PropertyTest) -> $"{p.Element}|{p.Property}|{p.Operation}") b.PropertyTests a.PropertyTests
        |> List.map (fun (_, x, y) ->
            let p = List.head (x @ y)
            change "property test" $"{p.Property} on {p.Element}" (resolve els p.Element))

    /// An API scenario belongs to the elements with an interface for its operation.
    let private scenarioChanges (b: Handover) (a: Handover) =
        let interfaces = b.Interfaces @ a.Interfaces
        diffBy (fun (s: ApiScenario) -> s.Id) b.ApiScenarios a.ApiScenarios
        |> List.map (fun (k, x, y) ->
            let ops = (x @ y) |> List.map (fun s -> s.OperationId) |> Set.ofList
            let named = interfaces |> List.filter (fun i -> ops.Contains i.Id) |> List.collect (fun i -> [ i.Element; i.From; i.To ])
            change "api scenario" k (if named.IsEmpty then None else ends named))

    let private observeChanges els (b: Handover) (a: Handover) =
        diffBy (fun (p: PObserveSpec) -> p.Spec) b.PObserve a.PObserve
        |> List.map (fun (k, x, y) -> change "p spec" k (match (x @ y) |> List.collect (fun p -> p.Elements) with [] -> None | named -> resolveAll els named))

    let private uncheckedChanges els (b: Handover) (a: Handover) =
        oneSided b.UiUnchecked a.UiUnchecked |> List.map (fun k -> change "ui unchecked" k (resolve els k))

    /// A rule with a scope is about the elements in it; one with none is about all code.
    let private invariantChanges (b: Handover) (a: Handover) =
        diffBy (fun (i: ModelInvariant) -> i.Id) b.Invariants a.Invariants
        |> List.map (fun (k, x, y) ->
            let scopes = (x @ y) |> List.map (fun i -> i.Scope)
            change "invariant" k (if scopes |> List.exists List.isEmpty then None else Some(List.concat scopes |> List.distinct)))

    /// The design's tokens, rules and settings that name no element: a change in any of them re-runs every task.
    let private wholeChanges (b: Handover) (a: Handover) =
        whole "protected paths" b.ProtectedPaths a.ProtectedPaths
        @ whole "event vocabulary" b.EventVocabulary a.EventVocabulary
        @ whole "design tokens" b.DesignTokens a.DesignTokens
        @ whole "requirement risk" b.RequirementRisk a.RequirementRisk
        @ whole "requirement data class" b.RequirementDataClass a.RequirementDataClass
        @ whole "references" b.References a.References
        @ whole "agent contracts" b.Contracts a.Contracts
        @ whole "uncovered agents" b.Uncovered a.Uncovered
        @ whole "entities" b.Entities a.Entities
        @ whole "skipped scenarios" b.ScenarioSkipped a.ScenarioSkipped
        @ whole "ui required" b.UiRequired a.UiRequired

    /// Every change between two freezes, in a fixed order. Empty when the design is the same (the handover's own `Id`, `Digest` and
    /// `DesignVersion` are not compared).
    let between (b: Handover) (a: Handover) : DesignChange list =
        let els = (b.Elements @ a.Elements) |> List.distinctBy (fun e -> e.Id)
        let criteria = (b.AcceptanceCriteria @ a.AcceptanceCriteria) |> List.distinctBy (fun c -> c.Id)
        elementChanges b a
        @ relationshipChanges b a
        @ relationshipDesignChanges b a
        @ interfaceChanges b a
        @ eventChanges b a
        @ contractChanges b a
        @ dependencyChanges b a
        @ criteriaChanges els b a
        @ specChanges els criteria b a
        @ checkChanges els criteria b a
        @ screenChanges els b a
        @ testChanges els b a
        @ propertyChanges els b a
        @ scenarioChanges b a
        @ observeChanges els b a
        @ uncheckedChanges els b a
        @ invariantChanges b a
        @ wholeChanges b a
