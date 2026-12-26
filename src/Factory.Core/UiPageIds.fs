namespace Factory.Core

open System
open System.Collections.Generic
open System.Text.Json
open System.Text.RegularExpressions

/// One way a page departs from its spec, by rule name. Detail names ids and tags, never sample values.
type UiCodeProblem = { Rule: string; Detail: string }

/// The `data-ui-id` half of the static page check, for a page and the popups (overlay screens) it hosts. The brief builds each popup's
/// spec inside the page, in the page's file or in files the page imports, so the page is judged against its own spec plus its popups'.
///
/// A static scan cannot tell which popup an occurrence belongs to (a popup is a component, not a place in the text), so ids are
/// judged by count: an id that `k` of the specs (page and popups) declare may appear at most `k` times and at least once.
/// Never rejected: a page that renders each spec's controls once, however the popups are split over files. Not caught: a duplicate
/// inside one popup while another spec also declares that id and has one fewer; a shared id (`cancel`) that one popup lacks while the
/// other renders it twice; a popup control placed in the wrong popup.
[<RequireQualifiedAccess>]
module UiPageIds =

    let private props (e: JsonElement) (name: string) =
        match e.TryGetProperty name with
        | true, v -> Some v
        | _ -> None

    let private str (e: JsonElement) (name: string) =
        match props e name with
        | Some v when v.ValueKind = JsonValueKind.String -> Some(v.GetString())
        | _ -> None

    /// placement id -> component, from every slot of the spec.
    let placements (spec: JsonElement) =
        match props spec "slots" with
        | Some slots when slots.ValueKind = JsonValueKind.Object ->
            [ for slot in slots.EnumerateObject() do
                  if slot.Value.ValueKind = JsonValueKind.Array then
                      for p in slot.Value.EnumerateArray() do
                          match str p "id", str p "component" with
                          | Some id, Some c -> yield id, c
                          | _ -> () ]
        | _ -> []

    let private placementsOf (specJson: string) =
        use d = JsonDocument.Parse specJson
        placements d.RootElement

    /// `lenient`: some local import of the page could not be read (an alias, or a file not there yet), so a popup's own ids may sit
    /// in a file the scan never saw: an id only a popup declares is then not reported missing.
    let check (pageSpec: string) (popupSpecs: string list) (lenient: bool) (code: string) : UiCodeProblem list =
        let pagePlacements = placementsOf pageSpec
        let specs = pagePlacements :: (popupSpecs |> List.map placementsOf)
        let pageIds = pagePlacements |> List.map fst |> Set.ofList
        // id -> (how many specs declare it, the components they place there), in first-seen order.
        let order = specs |> List.collect (List.map fst) |> List.distinct
        let declared =
            order |> List.map (fun id ->
                let own = specs |> List.filter (List.exists (fun (i, _) -> i = id))
                id, (own.Length, own |> List.collect (List.filter (fun (i, _) -> i = id) >> List.map snd) |> List.distinct)) |> Map.ofList
        let problems = ResizeArray<UiCodeProblem>()
        let add rule detail = problems.Add { Rule = rule; Detail = detail }

        let tags = Regex.Matches(code, @"<([A-Za-z][A-Za-z0-9.]*)\b") |> Seq.toList
        let found = Dictionary<string, ResizeArray<string>>()
        for m in Regex.Matches(code, """data-ui-id=\{?["']([\w-]+)["']\}?""") do
            let tag = tags |> List.filter (fun t -> t.Index < m.Index) |> List.tryLast |> Option.map (fun t -> t.Groups[1].Value) |> Option.defaultValue "?"
            let id = m.Groups[1].Value
            if not (found.ContainsKey id) then found[id] <- ResizeArray()
            found[id].Add tag
            let allowed = match Map.tryFind id declared with Some(k, _) -> max k 1 | None -> 1
            if found[id].Count > allowed then add (PageRule.name DuplicateId) $"duplicate data-ui-id '{id}'"
        for id in order do
            let k, comps = declared[id]
            match found.TryGetValue id with
            | true, tagsOf ->
                let ok = if k = 1 then List.contains tagsOf[0] comps else tagsOf |> Seq.exists (fun t -> List.contains t comps)
                let want = String.Join(">, <", comps)
                if not ok then add (PageRule.name PlacementComponent) $"'{id}' should be <{want}>, code has <{tagsOf[0]}>"
            | _ ->
                let what = String.Join("/", comps)
                if not (lenient && not (pageIds.Contains id)) then
                    add (PageRule.name PlacementMissing) $"spec placement '{id}' ({what}) has no element with data-ui-id=\"{id}\""
        for kv in found do
            let first = kv.Value[0]
            if not (declared.ContainsKey kv.Key) then add (PageRule.name UnspecifiedId) $"<{first} data-ui-id=\"{kv.Key}\"> is not in the spec"
        List.ofSeq problems

    let private codeExts = [ ".tsx"; ".ts"; ".jsx"; ".js" ]
    let private assetExts = [ ".css"; ".scss"; ".sass"; ".less"; ".json"; ".svg"; ".png"; ".jpg"; ".jpeg"; ".gif"; ".webp"; ".ico"; ".woff"; ".woff2"; ".md" ]

    /// `./x` or `../x` against the folder of `fromFile` (both repo-relative, `/` separated); None when it climbs out of the repo.
    let joinRel (fromFile: string) (spec: string) =
        let parts = ResizeArray(fromFile.Replace('\\', '/').Split('/') |> Array.rev |> Array.skip 1 |> Array.rev)
        let mutable ok = true
        for seg in spec.Split('/') do
            match seg with
            | "" | "." -> ()
            | ".." -> if parts.Count = 0 then ok <- false else parts.RemoveAt(parts.Count - 1)
            | s -> parts.Add s
        if ok then Some(String.Join("/", parts)) else None

    let candidates (basePath: string) =
        let stem = Regex.Replace(basePath, @"\.(jsx?|tsx?)$", "")
        [ basePath ] @ [ for e in codeExts -> stem + e ] @ [ for e in codeExts -> basePath + e ] @ [ for e in codeExts -> basePath + "/index" + e ]

    /// Every local file reached from `startFile` through its imports (a type-only import, a re-export and a dynamic import included), each with
    /// its text and the chain of files that reached it (start file first, the file itself last). A file for which `stop` is true is reported
    /// but not read further. Returns whether some local import could not be read (an alias such as `@/x`, or a file that is not there).
    let walkLocal (read: string -> string option) (stop: string -> bool) (startFile: string) (startCode: string) : (string * string * string list) list * bool =
        let start = startFile.Replace('\\', '/')
        let seen = HashSet<string>([ start ])
        let found = ResizeArray<string * string * string list>()
        let mutable unresolved = false
        let rec visit (file: string) (code: string) (chain: string list) =
            for m in Regex.Matches(code, """(?:\bfrom|\bimport)\s*\(?\s*["']([^"']+)["']""") do
                let spec = m.Groups[1].Value
                if spec.StartsWith "." then
                    if not (assetExts |> List.exists (fun e -> spec.EndsWith e)) then
                        match joinRel file spec |> Option.bind (fun b -> candidates b |> List.tryPick (fun c -> read c |> Option.map (fun t -> c, t))) with
                        | Some(path, text) ->
                            if seen.Add path && seen.Count <= 200 then
                                let here = chain @ [ path ]
                                found.Add(path, text, here)
                                if not (stop path) then visit path text here
                        | None -> unresolved <- true
                elif spec.StartsWith "@/" || spec.StartsWith "~/" || spec.StartsWith "#" then unresolved <- true
        visit start startCode [ start ]
        List.ofSeq found, unresolved

    /// The page's code with the text of the popup files it imports. A popup written in its own file is found through the page's local
    /// imports (followed through other local files too): every reached file that carries a literal `data-ui-id="x"` joins the text the check reads.
    /// A file with none (a mock or kit that only forwards the `data-ui-id` prop, a hook, a utility) is followed but never judged. Returns the text, and whether some local import
    /// could not be read (an alias such as `@/x`, or a file that is not there).
    let reachedFiles (read: string -> string option) (pageFile: string) (pageCode: string) : (string * string) list * bool =
        let files, unresolved = walkLocal read (fun _ -> false) pageFile pageCode
        let withIds = files |> List.filter (fun (_, text, _) -> Regex.IsMatch(text, """data-ui-id=\{?["'][\w-]+["']""")) |> List.map (fun (p, t, _) -> p, t)
        (pageFile.Replace('\\', '/'), pageCode) :: withIds, unresolved

    /// The text the page-wide rules read: the page and the popup files it reaches, joined.
    let withPopupFiles (read: string -> string option) (pageFile: string) (pageCode: string) : string * bool =
        let files, unresolved = reachedFiles read pageFile pageCode
        String.Join("\n", files |> List.map snd), unresolved
