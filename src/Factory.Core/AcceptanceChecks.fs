namespace Factory.Core

/// A UI criterion in this run's scope with a case that has no check of its own: designc generated that case as a skipped test,
/// so it can never go red or green and proves nothing.
type UnprovenCriterion =
    { Criterion: string
      Spec: string
      /// The states of the cases with no assertion, in designc's order.
      States: string list }

[<RequireQualifiedAccess>]
module AcceptanceChecks =
    /// Whether the criterion's spec belongs to an element this run builds. A spec that resolves to no element counts as in scope:
    /// a refusal that can be fixed in designc is safer than a criterion that silently proves nothing.
    let private inScope (h: Handover) (c: AcceptanceCheckCriterion) =
        match AcceptanceSpecs.failure h.Elements c.Spec with
        | Some { Element = Some e } -> e.InScope
        | _ -> true

    /// The in-scope criteria that have a visible case with `assertions: 0`. Empty when the handover does not say (key absent).
    let unproven (h: Handover) : UnprovenCriterion list =
        match h.AcceptanceChecks with
        | None -> []
        | Some criteria ->
            let visible = h.AcceptanceSpecs |> List.map (fun s -> s.Path) |> Set.ofList
            [ for c in criteria |> List.sortBy (fun c -> c.Criterion) do
                  if inScope h c && (visible.IsEmpty || visible.Contains c.Spec) then
                      match c.Cases |> List.filter (fun k -> k.Assertions = 0) |> List.sortBy (fun k -> k.Index) with
                      | [] -> ()
                      | missing -> yield { Criterion = c.Criterion; Spec = c.Spec; States = missing |> List.map (fun k -> k.State) } ]

    let private quoted (states: string list) =
        match states |> List.map (fun s -> $"'{s}'") with
        | [ one ] -> one
        | many -> String.concat ", " (List.take (many.Length - 1) many) + " and " + List.last many

    let private line (u: UnprovenCriterion) =
        let one = u.States.Length = 1
        let verb = if one then "has" else "have"
        let obj = if one then "it" else "them"
        $"{u.Criterion}: {quoted u.States} {verb} no check of its own, so nothing would prove {obj}."

    /// The refusal text: which criterion and cases, and where the fix is.
    let refusal (items: UnprovenCriterion list) : string =
        String.concat "\n" (items |> List.map line)
        + "\nThe fix is in designc: open the Send off pane, choose \"Draft the missing checks\", then freeze the handover again."

    /// One short line for a handover that does not record its checks (every handover frozen before designc wrote `acceptance_checks`).
    let unknownNote (h: Handover) : string option =
        if h.AcceptanceChecks.IsNone && not h.AcceptanceSpecs.IsEmpty then
            Some "This handover does not record which acceptance cases have checks of their own, so cases that prove nothing cannot be found. Freeze again from a newer designc to get that check."
        else None
