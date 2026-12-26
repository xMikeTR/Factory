namespace Factory.Core

open System.Text.RegularExpressions

/// Whether a file exports a popup's component. Three answers, because a static read cannot always tell: `Unknown` stays silent.
type ExportState =
    | Exports
    | NoExport
    | Unknown

/// The text-only parts of the popup layout check (`UiLayoutCheck` reads the files). Pure.
[<RequireQualifiedAccess>]
module UiPopupLayout =

    /// `Exports` for `export default`, `export const/function/class/... X`, `export { X }`, `export { Y as X }`; `Unknown` for `export *`,
    /// a re-export `export { .. } from`, and CommonJS exports; `NoExport` only when none of these appear.
    let exportState (comp: string) (code: string) : ExportState =
        let c = Regex.Escape comp
        let named = Regex.IsMatch(code, @"\bexport\s+(?:declare\s+)?(?:abstract\s+)?(?:async\s+)?(?:const|let|var|function\s*\*?|class|interface|type|enum)\s+" + c + @"\b")
        let braces = [ for m in Regex.Matches(code, @"\bexport\s*(?:type\s*)?\{([^}]*)\}(\s*from\b)?") -> m ]
        let listed = braces |> List.exists (fun m -> Regex.IsMatch(m.Groups[1].Value, @"\b" + c + @"\b") || Regex.IsMatch(m.Groups[1].Value, @"\bdefault\b"))
        if named || listed || Regex.IsMatch(code, @"\bexport\s+default\b") then Exports
        elif Regex.IsMatch(code, @"\bexport\s*\*") || braces |> List.exists (fun m -> m.Groups[2].Success)
             || Regex.IsMatch(code, @"\bmodule\.exports\b|\bexports\.\w+\s*=") then Unknown
        else NoExport

    /// The file declares the component itself (a function, const, let, var or class of that name), as opposed to importing it.
    let declares (comp: string) (code: string) : bool =
        Regex.IsMatch(code, @"\b(?:function\s*\*?|const|let|var|class)\s+" + Regex.Escape comp + @"\b")

    /// The file carries every given placement id as a literal `data-ui-id`; false when there are none.
    let carriesIds (ids: string list) (code: string) : bool =
        not ids.IsEmpty
        && ids |> List.forall (fun id -> Regex.IsMatch(code, """data-ui-id\s*=\s*\{?\s*["']""" + Regex.Escape id + """["']"""))
