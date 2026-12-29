namespace Factory.Core

/// What kind of code edge an adapter found: a project reference, a type used across assemblies, a TS import.
type EdgeKind =
    | ProjectReference
    | AssemblyUse
    | Import

/// A code edge between two design elements that the design does not allow.
type AllowViolation =
    { Kind: EdgeKind
      Edge: CodeEdge
      FromElement: ElementId
      ToElement: ElementId
      /// The repo context the edge was judged in (the task's repo); fixes only offer code of that repo.
      Repo: string option }

/// Architecture fitness from the design: code in one element's area may depend on another element's code only if the
/// design allows it (designc dependencies.json, or the plain relationships of an older handover). Directed.
[<RequireQualifiedAccess>]
module AllowedEdges =

    /// Who each element may depend on: dependencies.json when the handover has one, else the model's relationships as they are.
    let allows (h: Handover) : Map<ElementId, Set<ElementId>> =
        match h.Dependencies with
        | Some deps -> deps |> List.map (fun d -> d.Element, Set.ofList d.Allows) |> Map.ofList
        | None ->
            h.Relationships
            |> List.groupBy (fun r -> r.From)
            |> List.map (fun (from, rs) -> from, rs |> List.map (fun r -> r.To) |> Set.ofList)
            |> Map.ofList

    /// The repo a task works in: the single repo of its elements; None when they name none or more than one.
    let taskRepo (elements: ElementSpec list) (task: PlannedTask) : string option =
        elements
        |> List.filter (fun e -> List.contains e.Id task.Elements)
        |> List.choose (fun e -> e.Repo)
        |> List.distinct
        |> function [ r ] -> Some r | _ -> None

    /// The first element whose code area matches the path. In a run of the task's repo, only that repo's elements are candidates.
    let owner (elements: ElementSpec list) (repo: string option) (path: string) : ElementSpec option =
        elements
        |> List.filter (fun e -> match repo with Some r -> e.Repo = Some r | None -> true)
        |> List.tryFind (fun e -> e.CodeAreas |> List.exists (fun a -> PathPattern.matches a path))

    /// Edges that cross between two elements the design does not connect, in that direction. Code no element owns is not judged.
    let violations (h: Handover) (repo: string option) (kind: EdgeKind) (edges: CodeEdge list) : AllowViolation list =
        let allowed = allows h
        edges
        |> List.choose (fun edge ->
            match owner h.Elements repo edge.Source, owner h.Elements repo edge.Target with
            | Some a, Some b when a.Id <> b.Id && not ((allowed |> Map.tryFind a.Id |> Option.defaultValue Set.empty).Contains b.Id) ->
                Some { Kind = kind; Edge = edge; FromElement = a.Id; ToElement = b.Id; Repo = repo }
            | _ -> None)

    let private pairs (vs: AllowViolation list) = vs |> List.map (fun v -> v.FromElement, v.ToElement)

    /// The ratchet: an element pair the baseline already crossed is debt, not the task's doing.
    let newSince (baseline: AllowViolation list) (current: AllowViolation list) : AllowViolation list =
        let known = pairs baseline |> Set.ofList
        current |> List.filter (fun v -> not (known.Contains(v.FromElement, v.ToElement)))

    /// Debt: element pairs the baseline already crossed and the code still crosses. Distinct, in current order.
    /// Not blocking; alerted to Designc as `asbuilt_edge` so the model or the code can catch up.
    let debt (baseline: AllowViolation list) (current: AllowViolation list) : (ElementId * ElementId) list =
        let known = pairs baseline |> Set.ofList
        pairs current |> List.filter known.Contains |> List.distinct

    /// The current violations whose element pair the baseline already crossed: debt, edge by edge (with the file of each), where
    /// `debt` is by pair. The ratchet excuses these; IC7 (`TouchedClean`) stops excusing them in a file the task changed.
    let debtViolations (baseline: AllowViolation list) (current: AllowViolation list) : AllowViolation list =
        let known = pairs baseline |> Set.ofList
        current |> List.filter (fun v -> known.Contains(v.FromElement, v.ToElement))

    let private verb (kind: EdgeKind) =
        match kind with ProjectReference -> "project reference to" | AssemblyUse -> "uses types from" | Import -> "imports"

    /// Elements that `from` allows and that themselves allow `to`: the one-hop route the design permits. At most three, sorted.
    /// In a repo context, only intermediaries whose element lives in that repo are kept: another repo's project is not reachable from the task.
    let routesIn (h: Handover) (repo: string option) (from: ElementId) (target: ElementId) : ElementId list =
        let allowed = allows h
        let get e = allowed |> Map.tryFind e |> Option.defaultValue Set.empty
        let local (e: ElementId) =
            match repo with
            | None -> true
            | Some r -> h.Elements |> List.exists (fun el -> el.Id = e && el.Repo = Some r)
        get from
        |> Set.filter (fun via -> via <> target && via <> from && (get via).Contains target && local via)
        |> Set.toList
        |> List.sortBy (fun e -> e.Value)
        |> List.truncate 3

    let routes (h: Handover) (from: ElementId) (target: ElementId) : ElementId list = routesIn h None from target

    /// The fix text for a violation: what to do, from the design's own allow list.
    /// Every new violation prints this template (a brief, a verify failure, `arch check`).
    ///   [EDGE from->to] file what-was-found
    ///   Why: the element's design rationale, else the missing relationship
    ///   Fix: the route the design allows, else add the relationship or move the code
    ///   Model: the registry refs
    let explain (h: Handover) (v: AllowViolation) : string =
        let f, t = v.FromElement.Value, v.ToElement.Value
        // dependencies.json is present and the model already relates the pair, so the allow list left it out. Designc leaves out
        // structural relationships (an element and its own ancestor) and any involving a person; only another kind should have been listed.
        let modelHas = h.Relationships |> List.exists (fun r -> r.From = v.FromElement && r.To = v.ToElement)
        let kindOf (id: ElementId) = h.Elements |> List.tryFind (fun e -> e.Id = id) |> Option.bind (fun e -> e.Kind) |> Option.map (fun k -> k.ToLowerInvariant())
        let person id = kindOf id = Some "person"
        let nested = f.StartsWith(t + "/", System.StringComparison.Ordinal) || t.StartsWith(f + "/", System.StringComparison.Ordinal)
        let listedElsewhere = h.Dependencies.IsSome && modelHas
        let grantsCode = listedElsewhere && not (person v.FromElement) && not (person v.ToElement) && not nested
        let neutral = listedElsewhere && not grantsCode
        let relWhy =
            if grantsCode then $"The model has relationship {f} → {t} but the allow list lacks it."
            elif neutral then $"The model has relationship {f} → {t}, but it is structural or involves a person, so dependencies.json does not treat it as a code dependency."
            else $"The design has no relationship {f} → {t}."
        let why =
            // One line, and no doubled full stop: the rationale is free text from the model.
            let oneLine (w: string) = System.String.Join(" ", w.Split([| '\n'; '\r' |], System.StringSplitOptions.RemoveEmptyEntries ||| System.StringSplitOptions.TrimEntries)).TrimEnd('.', ' ')
            match h.Elements |> List.tryFind (fun e -> e.Id = v.FromElement) |> Option.bind (fun e -> e.Why) |> Option.map oneLine with
            | Some w when w <> "" -> $"{f}: {w}. {relWhy}"
            | _ -> relWhy
        let fix =
            match routesIn h v.Repo v.FromElement v.ToElement with
            | vias when listedElsewhere ->
                // dependencies.json is frozen and hashed with the handover: editing it breaks the next read, so the fix is upstream.
                let names = vias |> List.map (fun e -> e.Value) |> String.concat ", "
                let route = if vias.IsEmpty then "" else $"go through {names}: {f} allows it and it allows {t}. Otherwise "
                let rest =
                    if grantsCode then "remove the dependency or move the code; for an intentional design change, check why Designc did not emit it and generate a fresh handover (do not edit dependencies.json: it is checked against its frozen hash)."
                    else "remove the dependency or move the code. Freezing again will not authorize the edge: Designc leaves structural and person relationships out of dependencies.json."
                route + rest
            | [] -> "add the relationship in designc if it is intended (a new handover), or move the code."
            | vias ->
                let names = vias |> List.map (fun e -> e.Value) |> String.concat ", "
                $"go through {names}: {f} allows it and it allows {t}. Otherwise add the relationship in designc if it is intended, or move the code."
        String.concat "\n"
            [ $"[EDGE {f}->{t}] {v.Edge.Source} {verb v.Kind} {v.Edge.Target}"
              $"Why: {why}"
              $"Fix: {fix}"
              (if grantsCode then $"Model: element {f}, element {t}; relationship {f} → {t} present, allow-list entry absent"
               elif neutral then $"Model: element {f}, element {t}; relationship {f} → {t} present, not a code dependency in dependencies.json"
               else $"Model: element {f}, element {t}; relationship {f} → {t} absent") ]
