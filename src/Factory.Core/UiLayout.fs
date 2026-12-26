namespace Factory.Core

/// Where a popup's component goes, decided once per run (docs/changes/2026-12-26-popup-layout.md in designc). Pure: the caller reads the base branch.
[<RequireQualifiedAccess>]
module UiLayout =
    /// `planned` is designc's planned file, `shared` whether it is a shared file, `plannedExists` whether that file is on the base branch, and
    /// `holders` the base-branch files that already hold the popup (never the page's own file). Returns (file to use, file the popup should move out of).
    ///   planned file exists -> planned; popup in exactly one other file: not shared -> that file, shared -> planned and the old file recorded;
    ///   not found, or found in several files -> planned.
    let decide (planned: string) (shared: bool) (plannedExists: bool) (holders: string list) : string * string option =
        if plannedExists then planned, None
        else
            match holders |> List.distinct |> List.filter (fun f -> f <> planned) with
            | [ one ] -> if shared then planned, Some one else one, None
            | _ -> planned, None

    /// The handover with each decided popup's place set: (screen, file, moved-from). A screen not listed, or without a layout, is left as it was.
    let hydrate (decided: (string * string * string option) list) (handover: Handover) : Handover =
        if decided.IsEmpty then handover
        else
            { handover with
                Ui = handover.Ui |> List.map (fun s ->
                        match s.Layout, decided |> List.tryFind (fun (n, _, _) -> n = s.Screen) with
                        | Some l, Some(_, place, moved) -> { s with Layout = Some { l with Place = Some place; MovedFrom = moved } }
                        | _ -> s) }
