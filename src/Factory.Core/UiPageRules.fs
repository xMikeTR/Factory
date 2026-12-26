namespace Factory.Core

open System

/// The rules the static page check judges a page or a popup file by. One closed list: the check names its findings with `name`, and
/// the brief tells the agent the same rules with `line`, so text and check cannot drift. A new case does not compile until it has both.
type PageRule =
    | InlineStyle
    | RawValue
    | RawElement
    | Import
    | Uncatalogued
    | DuplicateId
    | UnspecifiedId
    | PlacementMissing
    | PlacementComponent
    | PopupMissing
    | PopupMisplaced
    | PopupImportsPage
    | PopupImportsPopup

[<RequireQualifiedAccess>]
module PageRule =

    /// Every rule, in the order the brief states them.
    let all =
        [ InlineStyle; RawValue; RawElement; Import; Uncatalogued; DuplicateId; UnspecifiedId; PlacementMissing; PlacementComponent
          PopupMissing; PopupMisplaced; PopupImportsPage; PopupImportsPopup ]

    /// The rule name a finding carries.
    let name rule =
        match rule with
        | InlineStyle -> "inline-style"
        | RawValue -> "raw-value"
        | RawElement -> "raw-element"
        | Import -> "import"
        | Uncatalogued -> "uncatalogued"
        | DuplicateId -> "duplicate-id"
        | UnspecifiedId -> "unspecified-id"
        | PlacementMissing -> "placement-missing"
        | PlacementComponent -> "placement-component"
        | PopupMissing -> "popup-missing"
        | PopupMisplaced -> "popup-misplaced"
        | PopupImportsPage -> "popup-imports-page"
        | PopupImportsPopup -> "popup-imports-popup"

    /// The rule in a plain line for the agent that writes the code.
    let line rule =
        match rule with
        | InlineStyle -> "No inline style={{...}} anywhere, including a popup backdrop or overlay: use the pack's components and tokens."
        | RawValue -> "No raw design values (px sizes, hex colours, rgb/rgba) in code: use tokens."
        | RawElement -> "No raw <button>, <table>, <input>, <select> or <h1>..<h6>: use the pack's components."
        | Import -> "Import each pack component from the module its manifest names, by the export it names."
        | Uncatalogued -> "Use only pack components that have an approved manifest in ui-contract/manifests."
        | DuplicateId -> "Each data-ui-id from the spec appears once, no more."
        | UnspecifiedId -> "No data-ui-id that the spec does not declare."
        | PlacementMissing -> "Every placement of the spec carries its data-ui-id."
        | PlacementComponent -> "Each data-ui-id sits on the component the spec places there."
        | PopupMissing -> "A popup's component is built in the file named for it and exported by its name."
        | PopupMisplaced -> "A popup is built only in the file named for it: not in the page's file, and not in another file."
        | PopupImportsPage -> "A popup's file does not import the page's file, directly or through a helper (a type-only import counts)."
        | PopupImportsPopup -> "A popup's file does not import another popup's file, directly or through a helper (a type-only import counts)."

    /// The rules whose findings belong to one file and need nothing but that file's text.
    let perFile = [ InlineStyle; RawValue; RawElement; Import; Uncatalogued ]

    let isPerFile (ruleName: string) = perFile |> List.exists (fun r -> name r = ruleName)

    /// The rules about where a popup's file is and what it imports; they are only stated when the handover names a file for a popup.
    let layout = [ PopupMissing; PopupMisplaced; PopupImportsPage; PopupImportsPopup ]

    let isLayout (ruleName: string) = layout |> List.exists (fun r -> name r = ruleName)

    /// The brief block: what a page or popup file is checked by, before it is written. `withLayout`: the handover has popups with a decided file.
    let section (withLayout: bool) : string =
        "Page rules (checked statically after your tests pass, on every page and popup file you write):\n"
        + String.Join("\n", all |> List.filter (fun r -> withLayout || not (List.contains r layout)) |> List.map (fun r -> "- " + line r))
