namespace Factory.Core

open System
open System.IO
open System.Text
open System.Text.Json

/// What an agent is told before it writes a page or a popup: the rules the static page check applies (`PageRule`), and for a modal
/// popup whether the pack provides the modal behaviour. Built from the same rule list as the check, so the two cannot drift.
[<RequireQualifiedAccess>]
module UiPageBrief =

    /// The popup's `host.mode` (`modal` or `anchored`) from its spec; None when the spec has none (an old handover) or another value.
    let hostMode (popup: UiScreen) : string option =
        try
            use d = JsonDocument.Parse popup.Spec.Text
            match d.RootElement.TryGetProperty "host" with
            | true, h when h.ValueKind = JsonValueKind.Object ->
                match h.TryGetProperty "mode" with
                | true, m when m.ValueKind = JsonValueKind.String && (m.GetString() = "modal" || m.GetString() = "anchored") -> Some(m.GetString())
                | _ -> None
            | _ -> None
        with :? JsonException -> None

    /// True when the popup's spec says `host.mode` is `modal`.
    let isModal (popup: UiScreen) : bool = hostMode popup = Some "modal"

    let private stem (pattern: string) =
        let name = pattern.Replace('\\', '/').Split('/') |> Array.last
        Path.GetFileNameWithoutExtension name

    /// The popups (overlay screens) this task builds: a popup with a decided file (`Layout.Place`) when one of its write patterns matches
    /// that file; otherwise one of its elements is named like the popup's component, or one of its write
    /// paths is a file named like it. Popups have no file of their own in the handover, so this is how the task is recognised.
    let popupsBuiltBy (all: UiScreen list) (elementNames: string list) (writes: string list) : UiScreen list =
        let overlays = UiOverlay.names all
        all |> List.filter (fun s ->
            overlays.Contains s.Screen
            && (match s.Layout |> Option.bind (fun l -> l.Place) with
                | Some place ->
                    writes |> List.exists (fun w -> match PathPattern.create w with Ok g -> PathPattern.matches g place | Error _ -> false)
                | None -> List.contains s.Component elementNames || writes |> List.exists (fun w -> stem w = s.Component)))

    let private fileName (p: string) = p.Replace('\\', '/').Split('/') |> Array.last
    let private manifestPath (c: UiText) = "ui-contract/manifests/" + fileName c.Path

    /// True when the popup's template copy says `provides: ["modal"]` and has a `layout` (the template is then the modal's provider).
    let templateProvidesModal (popup: UiScreen) : bool =
        try
            use d = JsonDocument.Parse popup.Template.Text
            match d.RootElement.TryGetProperty "provides" with
            | true, p when p.ValueKind = JsonValueKind.Array ->
                (p.EnumerateArray() |> Seq.exists (fun x -> x.ValueKind = JsonValueKind.String && x.GetString() = "modal"))
                && (UiBrief.layoutOf popup.Template.Text).IsSome
            | _ -> false
        with :? JsonException -> false

    let private modalLine (popup: UiScreen) =
        match popup.ModalComponents, UiBrief.layoutOf popup.Template.Text with
        | [], Some(i, e) when templateProvidesModal popup ->
            let how = if e = "default" then "its default export" else $"its export `{e}`"
            $"- Popup `{popup.Screen}` is modal. Its template (`ui-contract/templates/{fileName popup.Template.Path}`) provides the modal behaviour: use the `layout` component (`{i}`, {how}) as its template says, rather than hand-writing a backdrop or overlay."
        | [], _ ->
            $"- Popup `{popup.Screen}` is modal, but nothing in the pack provides modal behaviour. Do not hand-write a backdrop or overlay (no inline styles): leave the backdrop out, build the popup's content from the pack components within the rules above, and report that the pack has no modal provider."
        | cs, _ ->
            let ms = String.Join(", ", cs |> List.map (fun c -> $"`{manifestPath c}`"))
            $"- Popup `{popup.Screen}` is modal. The pack provides the modal behaviour: use the component described by {ms} as its manifest says (import, props), rather than hand-writing a backdrop or overlay."

    /// What the popup's own task is told about the role of its outermost element. The approved outline shows the contents only, so without
    /// this an agent following it leaves the role out and the page walk (which finds a popup by role) fails later in the page's task.
    let private roleLine (popup: UiScreen) =
        match hostMode popup with
        | Some mode ->
            let roles = if mode = "modal" then UiBrief.modalRoles else UiBrief.anchoredRoles
            let backdrop = if mode = "modal" then ", also when the backdrop is left out" else ""
            Some $"- Popup `{popup.Screen}` ({mode}): its outermost element must carry {roles}. The approved outline shows the popup's contents only, so this role on the wrapper is required and is not a deviation from it{backdrop}. If the wrapper comes from a pack component or template layout that already provides the role, use that and do not add a second one."
        | None -> None

    /// The block for a task that writes a page (`pages`) or builds popups (`popups`); None when it does neither.
    /// A page's modal popups are told to its writer too, so the page does not wrap them in a backdrop of its own.
    let section (all: UiScreen list) (pages: UiScreen list) (popups: UiScreen list) : string option =
        let hosted = pages |> List.collect (fun p -> p.Overlays) |> List.choose (fun o -> all |> List.tryFind (fun s -> s.Screen = o))
        let modal = (popups @ hosted) |> List.distinctBy (fun s -> s.Screen) |> List.filter isModal
        if pages.IsEmpty && popups.IsEmpty then None
        else
            let sb = StringBuilder()
            let withLayout = all |> List.exists (fun s -> s.Layout |> Option.bind (fun l -> l.Place) |> Option.isSome)
            sb.AppendLine("## Page rules (fixed; checked after your tests pass)").AppendLine().AppendLine(PageRule.section withLayout : string) |> ignore
            if not modal.IsEmpty then
                sb.AppendLine().AppendLine("Modal popups:") |> ignore
                for p in modal do sb.AppendLine(modalLine p : string) |> ignore
            let place (s: UiScreen) = s.Layout |> Option.bind (fun l -> l.Place)
            let built = popups |> List.choose (fun p -> place p |> Option.map (fun f -> p, f))
            let imported =
                hosted |> List.filter (fun h -> (place h).IsSome && not (popups |> List.exists (fun p -> p.Screen = h.Screen)))
                |> List.distinctBy (fun h -> h.Screen)
            if not built.IsEmpty || not imported.IsEmpty then
                sb.AppendLine().AppendLine("Popup files:") |> ignore
                for p, f in built do
                    sb.AppendLine($"- Component `{p.Component}` of popup `{p.Screen}` belongs in `{f}`, exported by that name; small helpers go beside it; it must not import the page or another popup.") |> ignore
                    match p.Layout |> Option.bind (fun l -> l.MovedFrom) with
                    | Some old -> sb.AppendLine($"  It moves out of `{old}`: delete that file, or, if a file this task may not write still imports it, leave it as a one-line re-export of `{f}`; update the imports within the paths this task may write.") |> ignore
                    | None -> ()
                for h in imported do
                    sb.AppendLine($"- Import `{h.Component}` from `{(place h).Value}`; other tasks built it, so do not rebuild or copy it.") |> ignore
                if not imported.IsEmpty then
                    sb.AppendLine("- Keep the page's file to layout and wiring. Put API calls in `src/data/` unless the repo already has its own place for them.") |> ignore
            let roles = popups |> List.choose roleLine
            if not roles.IsEmpty then
                sb.AppendLine().AppendLine("Popup roles (the page's tests find a popup by its role):") |> ignore
                for l in roles do sb.AppendLine l |> ignore
            Some(sb.ToString())
