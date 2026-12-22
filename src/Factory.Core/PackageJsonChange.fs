namespace Factory.Core

open System
open System.IO
open System.Text.Json.Nodes

/// What an agent may change in the files `npm ci` reads before the factory restores with the network on.
/// Same shape as ProjectFileChange: what the repo already had is trusted, only entries that are new or
/// changed against `before` are checked. Dependencies must come from the registry (no git, url, file, link or
/// alias specs), install-time lifecycle scripts cannot be added, and a lockfile may only resolve from the
/// pinned registry. The registry itself is fixed by the image, so `.npmrc` cannot change.
[<RequireQualifiedAccess>]
module PackageJsonChange =

    let registry = "https://registry.npmjs.org/"

    let private fileName (path: string) = Path.GetFileName(path.Replace('\\', '/')).ToLowerInvariant()

    /// Whether a repo path is read by `npm ci`.
    let affects (path: string) =
        match fileName path with
        | "package.json" | "package-lock.json" | ".npmrc" -> true
        | _ -> false

    let private lifecycle =
        set [ "preinstall"; "install"; "postinstall"; "prepublish"; "preprepare"; "prepare"; "postprepare"
              "prepublishonly"; "prepack"; "postpack"; "dependencies" ]

    let private depSections = [ "dependencies"; "devDependencies"; "optionalDependencies"; "peerDependencies" ]

    let private fromElsewhere (spec: string) =
        let s = spec.Trim().ToLowerInvariant()
        s.Contains "://" || s.StartsWith "git" || s.StartsWith "github:" || s.StartsWith "gitlab:" || s.StartsWith "bitbucket:"
        || s.StartsWith "file:" || s.StartsWith "link:" || s.StartsWith "npm:" || s.StartsWith "workspace:" || s.StartsWith "portal:"
        || (s.Contains "/" && not (s.StartsWith "@") && not (s.Contains " ")) // user/repo shorthand

    let private parse (text: string) : Result<JsonNode, string> =
        try
            match JsonNode.Parse text with
            | null -> Error "empty JSON"
            | n -> Ok n
        with e -> Error $"not valid JSON: {e.Message}"

    let private entries (n: JsonNode) : (string * JsonNode) list =
        match n with
        | :? JsonObject as o -> [ for kv in o -> kv.Key, kv.Value ]
        | _ -> []

    let private text (n: JsonNode) = if isNull n then "" else n.ToJsonString()

    /// Entries of `section` in `after` that are not identical in `before`.
    let private changed (before: JsonNode option) (after: JsonNode) (section: string) =
        let get (n: JsonNode) = match n with :? JsonObject as o when o.ContainsKey section -> o.[section] | _ -> null
        let old = before |> Option.map (get >> entries >> Map.ofList) |> Option.defaultValue Map.empty
        entries (get after) |> List.filter (fun (k, v) -> match Map.tryFind k old with Some o -> text o <> text v | None -> true)

    let rec private overrideErrors (path: string) (key: string, v: JsonNode) : string list =
        match v with
        | :? JsonObject -> entries v |> List.collect (fun (k, c) -> overrideErrors path (k, c))
        | _ ->
            let spec = if isNull v then "" else v.ToString()
            if fromElsewhere spec then [ $"{path}: override {key} = {spec} does not come from the registry" ] else []

    let private packageJson (path: string) (before: string option) (after: string) : string list =
        match parse after with
        | Error e -> [ $"{path}: {e}" ]
        | Ok doc ->
            let old = before |> Option.bind (parse >> Result.toOption)
            let deps =
                depSections
                |> List.collect (fun s ->
                    changed old doc s
                    |> List.choose (fun (k, v) ->
                        let spec = if isNull v then "" else v.ToString()
                        if fromElsewhere spec then Some $"{path}: {s}.{k} = {spec} does not come from the registry (use a version range; git, url, file, link and alias specs are refused)" else None))
            let scripts =
                changed old doc "scripts"
                |> List.choose (fun (k, _) ->
                    if Set.contains (k.ToLowerInvariant()) lifecycle then Some $"{path}: script {k} runs at install time and cannot be added or changed in a task" else None)
            let overrides = [ "overrides"; "resolutions" ] |> List.collect (fun s -> changed old doc s |> List.collect (overrideErrors path))
            let bundled =
                [ "bundleDependencies"; "bundledDependencies" ]
                |> List.collect (fun s ->
                    let get (n: JsonNode) = match n with :? JsonObject as o when o.ContainsKey s -> text o.[s] | _ -> ""
                    if get doc = "" || get doc = (old |> Option.map get |> Option.defaultValue "") then []
                    else [ $"{path}: {s} ships packages that skip the registry" ])
            deps @ scripts @ overrides @ bundled

    /// Whether `url` is inside `registry`: both https, same host and port, and the registry's path segments are the first
    /// segments of the url's (so `/npm/registry-evil/` is not inside `/npm/registry/`). Anything that could hide a segment
    /// (user info, dot segments, encoded dots, slashes or backslashes) is not inside.
    let private within (registry: string) (url: string) =
        let ok (u: Uri) = u.Scheme = Uri.UriSchemeHttps && String.IsNullOrEmpty u.UserInfo
        match Uri.TryCreate(registry, UriKind.Absolute), Uri.TryCreate(url, UriKind.Absolute) with
        | (true, r), (true, u) when ok r && ok u && r.Host = u.Host && r.Port = u.Port ->
            let lower = url.ToLowerInvariant()
            let hidden = lower.Contains "%2e" || lower.Contains "%2f" || lower.Contains "%5c" || lower.Contains "\\"
            let segs (x: Uri) = x.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries) |> List.ofArray
            let rs, us = segs r, segs u
            not hidden && not (List.contains ".." us) && not (List.contains "." us) && us.Length >= rs.Length && List.take rs.Length us = rs
        | _ -> false

    /// The scope of a package name (`@acme/ui` is `@acme`), or "".
    let private scopeOf (name: string) = if name.StartsWith "@" && name.Contains "/" then name.Substring(0, name.IndexOf '/') else ""

    /// Where a lockfile entry for package `name` may resolve from. `feed` is None for the pinned npmjs registry only; with
    /// registries (scope or "" for the default, first listed wins) a scope that has one resolves only from it, anything
    /// else from npmjs or any named registry.
    let private resolvesFrom (feed: (string * string) list option) (name: string) (url: string) =
        match feed with
        | None -> url.StartsWith registry
        | Some regs ->
            match scopeOf name, regs |> List.tryFind (fun (s, _) -> s <> "" && s = scopeOf name) with
            | _, Some(_, r) -> within r url
            | _ -> url.StartsWith registry || regs |> List.exists (fun (_, r) -> within r url)

    let private where (feed: (string * string) list option) =
        match feed with
        | None -> $"not from the pinned registry {registry}"
        | Some _ -> $"not from {registry} or a registry .npmrc names (a scope with a registry resolves only from it)"

    let private lockfile (feed: (string * string) list option) (path: string) (before: string option) (after: string) : string list =
        match parse after with
        | Error e -> [ $"{path}: {e}" ]
        | Ok doc ->
            let old = before |> Option.bind (parse >> Result.toOption)
            // Version 2 and 3 list `packages` by path; version 1 (and 2, for old npm) nests `dependencies`, where a git
            // dependency's `version` is its spec and `resolved` is the tarball.
            let rec legacy (k: string, v: JsonNode) : string list =
                match v with
                | :? JsonObject as o ->
                    let version = match o.["version"] with null -> "" | n -> n.ToString()
                    [ if fromElsewhere version then $"{path}: {k} is locked to {version}, which does not come from the registry"
                      match o.["resolved"] with
                      | null -> ()
                      | r when not (resolvesFrom feed k (r.ToString())) -> $"{path}: {k} resolves from {r}, {where feed}"
                      | _ -> ()
                      yield! entries o.["dependencies"] |> List.collect legacy ]
                | _ -> []
            let modern =
                changed old doc "packages"
                |> List.choose (fun (k, v) ->
                    match v with
                    | :? JsonObject as o when o.ContainsKey "resolved" && not (isNull o.["resolved"]) ->
                        let url = o.["resolved"].ToString()
                        let name = match k.LastIndexOf "node_modules/" with -1 -> k | i -> k.Substring(i + "node_modules/".Length)
                        if resolvesFrom feed name url then None else Some $"{path}: {k} resolves from {url}, {where feed}"
                    | _ -> None)
            modern @ (changed old doc "dependencies" |> List.collect legacy)

    /// The rule for one changed npm restore input, with the registries a private feed names (None: only the pinned one, `.npmrc` never
    /// allowed). With registries (scope or "" for the default, ordered by precedence) a lockfile entry may also resolve from them,
    /// and a `.npmrc` may stay exactly as HEAD has it (line endings and trailing space aside) but never change or appear.
    let reviewWith (feed: (string * string) list option) (path: string) (before: string option) (after: string option) : Result<unit, string list> =
        let norm (t: string) = t.Replace("\r\n", "\n").TrimEnd()
        match after with
        | None -> Ok()
        | Some a when fileName path = ".npmrc" ->
            match feed, before with
            | Some _, Some b when norm b = norm a -> Ok()
            | Some _, _ -> Error [ $"{path}: this task changed or added it; .npmrc is HEAD's, because it outranks the login's own settings and could send it to another registry" ]
            | None, Some b when norm b = norm a ->
                Error [ $"{path}: the repo has its own .npmrc, which the restore does not use; set FACTORY_NPMRC to the path of your npmrc to use its registries (see docs/sandbox.md, Private npm feed)" ]
            | None, _ -> Error [ $"{path}: the registry is fixed by the factory; .npmrc cannot change" ]
        | Some text ->
            let errors =
                match fileName path with
                | "package.json" -> packageJson path before text
                | "package-lock.json" -> lockfile feed path before text
                | _ -> []
            if errors.IsEmpty then Ok() else Error errors

    /// The rule for one changed npm restore input, for the pinned registry only. `after` is None when the file was deleted, which is always fine.
    let review (path: string) (before: string option) (after: string option) : Result<unit, string list> = reviewWith None path before after
