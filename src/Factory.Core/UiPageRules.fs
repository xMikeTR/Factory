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

[<RequireQualifiedAccess>]
module PageRule =

    /// Every rule, in the order the brief states them.
    let all =
        [ InlineStyle; RawValue; RawElement; Import; Uncatalogued; DuplicateId; UnspecifiedId; PlacementMissing; PlacementComponent ]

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

    /// The rules whose findings belong to one file and need nothing but that file's text.
    let perFile = [ InlineStyle; RawValue; RawElement; Import; Uncatalogued ]

    let isPerFile (ruleName: string) = perFile |> List.exists (fun r -> name r = ruleName)

    /// The brief block: what a page or popup file is checked by, before it is written.
    let section () : string =
        "Page rules (checked statically after your tests pass, on every page and popup file you write):\n"
        + String.Join("\n", all |> List.map (fun r -> "- " + line r))
