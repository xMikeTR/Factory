namespace Factory.Core

open System
open System.Text.RegularExpressions

/// Checks that need no model: whether a handover can be planned at all. A frozen element without a code area leaves
/// every write outside it, so the planner would burn its attempts on errors it can never fix.
[<RequireQualifiedAccess>]
module PlanPreflight =
    let private inScope (h: Handover) = h.Elements |> List.filter (fun e -> e.InScope)

    /// Only containers and components are built. A person or software system in scope has no code to write; a handover
    /// that carries no kind (frozen before kinds were carried) checks every in-scope element.
    let private buildable (e: ElementSpec) =
        match e.Kind with
        | Some k -> k = "container" || k = "component"
        | None -> true

    /// One reason a handover cannot be planned. `Message` is the whole sentence the run reports; `Fix` is the designc action alone.
    type Issue =
        { Code: string
          Element: string option
          Decision: string option
          Message: string
          Fix: string }

    let private noScopeFix = "Open the work item, add its elements to the scope, freeze again."
    let private noCodeFix = "Open the work item, Suggest code areas (or give it or its container d.code), freeze again."
    let private uncoverableFix = "Bind the decision to an element that is in scope and has a code area (give it or its container d.code), then freeze again."

    /// A decision no plan can cover: a task covers a decision only through a linked element the decision binds, and a task
    /// links only in-scope elements and writes only inside their code areas. When none of the bound elements is in scope with
    /// a code area, UncoveredDecision is certain, however well the planner plans.
    let private uncoverable (h: Handover) : Issue list =
        let plannable = h.Elements |> List.filter (fun e -> e.InScope && not e.CodeAreas.IsEmpty) |> List.map (fun e -> e.Id) |> Set.ofList
        [ for d in h.Decisions do
              if not (d.Binds |> List.exists plannable.Contains) then
                  let why =
                      if d.Binds.IsEmpty then "binds no element"
                      else "binds no element that is in scope with a code area"
                  { Code = "DECISION_NOT_PLANNABLE"
                    Element = None
                    Decision = Some d.Id.Value
                    Message = $"Cannot plan: decision {d.Id.Value} {why}, so no task could cover it and the plan would be refused as UncoveredDecision. In designc: {uncoverableFix}"
                    Fix = uncoverableFix } ]

    /// Why the handover cannot be planned, one issue each; empty when it can.
    let issues (h: Handover) : Issue list =
        match inScope h with
        | [] ->
            [ { Code = "NO_ELEMENTS_IN_SCOPE"
                Element = None
                Decision = None
                Message = $"Cannot plan: the work has no elements in scope, so there is nothing to build. In designc: {noScopeFix}"
                Fix = noScopeFix } ]
        | els ->
            [ for e in els do
                  if buildable e && e.CodeAreas.IsEmpty then
                      { Code = "NO_CODE_AREA"
                        Element = Some e.Id.Value
                        Decision = None
                        Message = $"Cannot plan: {e.Name} has no code area, own or inherited from its container, so every write would be outside it. In designc: {noCodeFix}"
                        Fix = noCodeFix }
              yield! uncoverable h ]

    /// Why the handover cannot be planned; empty when it can.
    let check (h: Handover) : string list = issues h |> List.map (fun i -> i.Message)

    /// The planner brief's "## Where you may write" section: each in-scope element and its code-area globs, and the
    /// elements a task may link. None when no element is in scope.
    let briefSection (h: Handover) : string option =
        match inScope h with
        | [] -> None
        | els ->
            let lines = ResizeArray<string>()
            lines.Add "## Where you may write"
            lines.Add "A task's `writes` and `testWrites` must each lie within the code areas of the elements it links. Link only these elements; any other id is refused."
            for e in els do
                let areas = e.CodeAreas |> List.map (fun p -> $"`{p.Value}`") |> String.concat ", "
                lines.Add $"- {e.Id.Value} ({e.Name}): {areas}"
            Some(String.Join("\n", lines))

    /// Sorted, deduplicated, trimmed: two attempts that fail alike compare equal.
    let normalise (errors: string seq) : string list =
        errors |> Seq.map (fun e -> e.Trim()) |> Seq.filter (fun e -> e <> "") |> Seq.distinct |> Seq.sort |> List.ofSeq

    let private unknownRx = Regex("references element '([^']+)', which is not in the handover package", RegexOptions.Compiled)

    /// Element ids the plan named that the handover does not carry (the planner cannot fix these itself).
    let missingElements (errors: string seq) : string list =
        errors |> Seq.collect (fun e -> unknownRx.Matches e |> Seq.map (fun m -> m.Groups.[1].Value)) |> Seq.distinct |> List.ofSeq

    /// What to tell the human when planning failed for good; None when the errors are ones the planner could have fixed.
    let guidance (errors: string seq) : string option =
        match missingElements errors with
        | [] -> None
        | names ->
            let joined = String.Join(", ", names)
            Some $"The plan needs elements the handover does not carry: {joined}. Either they are not in the design (add them in designc, or to this item's scope), or they are but have no code area, own or inherited from their container (give them or their container d.code). Then freeze again."
