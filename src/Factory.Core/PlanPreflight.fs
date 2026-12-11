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

    /// Why the handover cannot be planned; empty when it can.
    let check (h: Handover) : string list =
        match inScope h with
        | [] -> [ "Cannot plan: the work has no elements in scope, so there is nothing to build. In designc: open the work item, add its elements to the scope, freeze again." ]
        | els ->
            [ for e in els do
                  if buildable e && e.CodeAreas.IsEmpty then
                      $"Cannot plan: {e.Name} has no code area, own or inherited from its container, so every write would be outside it. In designc: open the work item, Suggest code areas (or give it or its container d.code), freeze again." ]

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
