namespace Factory.Core

open System
open System.Text
open System.Text.Json
open System.Text.RegularExpressions

/// Text the generated UI tests share (docs/ui-contract-verify.md, "Generated registry and setup"). Pure strings: the tests that
/// use them are written by the Factory into scratch copies or seeded as the Factory's own files, never by an agent.
[<RequireQualifiedAccess>]
module UiTestParts =

    /// `ui-contract/setup.tsx` is optional, and its default export is a component that renders its children (theme provider, global CSS).
    /// `wrapped` puts it around a component and is the component itself when there is no setup file, so the output is then what it was
    /// without this code. The tests call it on the Page and on every layout (the kit's `previewTests` and `holdoutTests` render
    /// `<div data-testid="ui-root">` themselves, so the wrapper cannot go outside it from here; it sits directly inside it, around the layout or the page).
    let setup = """
// ui-contract/setup.tsx (the app's, optional): wraps the layout or page inside ui-root, in the preview, the page, the holdout and the replay.
const setupModules = import.meta.glob("../setup.{tsx,jsx}", { eager: true }) as Record<string, { default?: React.ComponentType<{ children?: React.ReactNode }> }>;
const setupModule = Object.values(setupModules)[0];
if (setupModule && !setupModule.default) throw new Error("setup_export_missing: ui-contract/setup has no default export (a component that renders its children)");
const Setup = setupModule?.default;
const wrapped = (C: React.ComponentType<any>): React.ComponentType<any> => (Setup ? (props: any) => <Setup><C {...props} /></Setup> : C);
const wrappedAll = (all: Record<string, React.ComponentType<any>>) => Object.fromEntries(Object.entries(all).map(([k, C]) => [k, wrapped(C)]));
"""

    /// The page, as a named export called like the spec's component or as the default export (a clear error when it has neither).
    let page = """
import * as PageModule from "../../@FILE@";
const pageExports = PageModule as Record<string, unknown>;
const FoundPage = (pageExports["@COMPONENT@"] ?? pageExports["default"]) as React.ComponentType<any> | undefined;
if (!FoundPage) throw new Error("page_export_missing: @FILE@ exports neither `@COMPONENT@` nor a default export");
const Page = wrapped(FoundPage);
"""

    let private noExtension (file: string) = Regex.Replace(file.Replace('\\', '/'), @"\.[A-Za-z0-9]+$", "")

    /// The page import and the setup wrapper, for a test file that imports React itself.
    let pageAndSetup (component': string) (file: string) : string =
        setup + page.Replace("@COMPONENT@", component').Replace("@FILE@", noExtension file)

/// Writes `ui-contract/registry.generated.tsx` from a pack's manifests and templates, for an app that has no `ui-contract/registry.*` of its own.
/// Pure: text in, text out. It reads only the fields the registry needs:
///   component manifest  `name`, `import` (module specifier), optional `export`: "default" | "named" (absent = named, with the manifest's name)
///   template            `name`, `slots` (top-level keys, in order), optional `layout`: { "import": module, "export": "default" | <name> }
/// A template without `layout` gets a plain layout: each top-level slot's prop in template order inside an unstyled <div>.
/// A module specifier is copied as written (escaped, never rewritten): a package name or an app alias resolves as it does in the app, and a
/// relative one resolves from `ui-contract/`, the folder the generated file sits in.
[<RequireQualifiedAccess>]
module UiRegistryGen =

    type private Comp = { Name: string; Module: string; IsDefault: bool }
    type private Layout = { Template: string; Slots: string list; Import: (string * string) option }

    let private identifier = Regex(@"^[A-Za-z_$][A-Za-z0-9_$]*$", RegexOptions.Compiled)

    /// A JavaScript string literal: quotes, backslashes, control characters and the two line separators are escaped.
    let quote (s: string) : string =
        let sb = StringBuilder("\"")
        for c in s do
            match c with
            | '"' -> sb.Append "\\\"" |> ignore
            | '\\' -> sb.Append "\\\\" |> ignore
            | '\n' -> sb.Append "\\n" |> ignore
            | '\r' -> sb.Append "\\r" |> ignore
            | '\t' -> sb.Append "\\t" |> ignore
            | c when c < ' ' || c = ' ' || c = ' ' -> sb.Append("\\u").Append((int c).ToString("x4")) |> ignore
            | c -> sb.Append c |> ignore
        sb.Append('"').ToString()

    let private text (e: JsonElement) (name: string) =
        match e.TryGetProperty name with
        | true, v -> Some v
        | _ -> None

    let private shown (s: string) = if s.Length > 60 then s.Substring(0, 60) + "..." else s

    let private parseComponent (json: string) : Result<Comp, string> =
        try
            use doc = JsonDocument.Parse json
            let root = doc.RootElement
            let name =
                match text root "name" with
                | Some v when v.ValueKind = JsonValueKind.String -> v.GetString()
                | _ -> ""
            if name = "" then Error "a component manifest has no `name`"
            elif not (identifier.IsMatch name) then Error $"component {quote (shown name)}: `name` must be a valid identifier, because pages use it as a tag"
            else
                match text root "import" with
                | Some v when v.ValueKind = JsonValueKind.String && v.GetString().Trim() <> "" ->
                    let isDefault =
                        match text root "export" with
                        | None -> Ok false
                        | Some v when v.ValueKind = JsonValueKind.String && v.GetString() = "default" -> Ok true
                        | Some v when v.ValueKind = JsonValueKind.String && v.GetString() = "named" -> Ok false
                        | Some _ -> Error $"component {name}: `export` must be \"default\" or \"named\""
                    isDefault |> Result.map (fun d -> { Name = name; Module = v.GetString(); IsDefault = d })
                | _ -> Error $"component {name}: `import` must be a non-empty module specifier"
        with :? JsonException as e -> Error $"a component manifest is not valid JSON: {e.Message}"

    let private parseTemplate (json: string) : Result<Layout, string> =
        try
            use doc = JsonDocument.Parse json
            let root = doc.RootElement
            let name =
                match text root "name" with
                | Some v when v.ValueKind = JsonValueKind.String -> v.GetString()
                | _ -> ""
            if name = "" then Error "a template has no `name`"
            else
                let slots =
                    match text root "slots" with
                    | Some s when s.ValueKind = JsonValueKind.Object -> [ for p in s.EnumerateObject() do if not (p.Name.Contains '.') then yield p.Name ]
                    | _ -> []
                match text root "layout" with
                | None -> Ok { Template = name; Slots = slots; Import = None }
                | Some l when l.ValueKind = JsonValueKind.Null -> Ok { Template = name; Slots = slots; Import = None }
                | Some l when l.ValueKind = JsonValueKind.Object ->
                    let str k = match text l k with | Some v when v.ValueKind = JsonValueKind.String && v.GetString().Trim() <> "" -> Some(v.GetString()) | _ -> None
                    match str "import", str "export" with
                    | Some m, Some e when e = "default" || identifier.IsMatch e -> Ok { Template = name; Slots = slots; Import = Some(m, e) }
                    | Some _, Some e -> Error $"template {quote (shown name)}: layout `export` {quote (shown e)} is not \"default\" or a valid export name"
                    | _ -> Error $"template {quote (shown name)}: `layout` needs both `import` (a module) and `export` (\"default\" or a name)"
                | Some _ -> Error $"template {quote (shown name)}: `layout` must be an object with `import` and `export`"
        with :? JsonException as e -> Error $"a template is not valid JSON: {e.Message}"

    let private importLine (local: string) (export: string) (isDefault: bool) (modul: string) =
        if isDefault then $"import {local} from {quote modul};"
        else $"import {{ {export} as {local} }} from {quote modul};"

    /// The text of `registry.generated.tsx` for these manifests and templates, or every problem found (plain sentences, never broken code).
    /// The same manifest or template given twice is fine; two different ones with one name are a problem.
    let generate (manifestJsons: string list) (templateJsons: string list) : Result<string, string list> =
        let comps = manifestJsons |> List.map parseComponent
        let layouts = templateJsons |> List.map parseTemplate
        let errors =
            [ for r in comps do match r with | Error e -> yield e | _ -> ()
              for r in layouts do match r with | Error e -> yield e | _ -> () ]
        let good = [ for r in comps do match r with | Ok c -> yield c | _ -> () ]
        let goodLayouts = [ for r in layouts do match r with | Ok l -> yield l | _ -> () ]
        let clashes =
            [ for (name, group) in good |> List.distinct |> List.groupBy (fun c -> c.Name) do
                  if group.Length > 1 then yield $"component {name} has {group.Length} different manifests"
              for (name, group) in goodLayouts |> List.distinct |> List.groupBy (fun l -> l.Template) do
                  if group.Length > 1 then yield $"template {quote (shown name)} has {group.Length} different definitions" ]
        if not (errors @ clashes).IsEmpty then Error(errors @ clashes)
        else
            let comps = good |> List.distinct |> List.sortWith (fun a b -> String.CompareOrdinal(a.Name, b.Name))
            let layouts = goodLayouts |> List.distinct |> List.sortWith (fun a b -> String.CompareOrdinal(a.Template, b.Template))
            let plain = layouts |> List.exists (fun l -> l.Import.IsNone)
            // Local names are generated from a counter or a manifest name behind a prefix, so a component and a layout (or two components
            // that share a module) can never collide with each other, with `React`, or with anything the app exports.
            let lines = ResizeArray<string>()
            lines.Add "// Generated by the Factory from the UI pack's manifests and templates. Never edit and never commit: it is written again for each run."
            if plain then lines.Add "import React from \"react\";"
            for c in comps do lines.Add(importLine ("__c_" + c.Name) c.Name c.IsDefault c.Module)
            let layoutLocals =
                layouts
                |> List.mapi (fun i l ->
                    match l.Import with
                    | Some(m, e) -> lines.Add(importLine $"__l_{i}" e (e = "default") m); l, $"__l_{i}"
                    | None -> l, $"__plain_{i}")
            lines.Add ""
            for (l, local) in layoutLocals do
                if l.Import.IsNone then
                    let body = String.Join("", l.Slots |> List.map (fun s -> "{props[" + quote s + "]}"))
                    lines.Add $"const {local} = (props: Record<string, React.ReactNode>) => <div>{body}</div>;"
            lines.Add "export const components = {"
            for c in comps do lines.Add $"  {quote c.Name}: __c_{c.Name},"
            lines.Add "};"
            lines.Add "export const layouts = {"
            for (l, local) in layoutLocals do lines.Add $"  {quote l.Template}: {local},"
            lines.Add "};"
            Ok(String.Join("\n", lines) + "\n")

    /// The component names a spec places (in any slot) and its template name.
    let specNeeds (specJson: string) : string list * string option =
        use doc = JsonDocument.Parse specJson
        let root = doc.RootElement
        let comps =
            match text root "slots" with
            | Some slots when slots.ValueKind = JsonValueKind.Object ->
                [ for slot in slots.EnumerateObject() do
                      if slot.Value.ValueKind = JsonValueKind.Array then
                          for p in slot.Value.EnumerateArray() do
                              match text p "component" with
                              | Some c when c.ValueKind = JsonValueKind.String -> yield c.GetString()
                              | _ -> () ]
                |> List.distinct
            | _ -> []
        let template = match text root "template" with | Some t when t.ValueKind = JsonValueKind.String -> Some(t.GetString()) | _ -> None
        comps, template

    let private nameOf (json: string) =
        try
            use doc = JsonDocument.Parse json
            match text doc.RootElement "name" with
            | Some v when v.ValueKind = JsonValueKind.String -> Some(v.GetString())
            | _ -> None
        with :? JsonException -> None

    /// The registry for these screens: only the components they place and the templates they use are read, so a broken manifest nobody
    /// places cannot stop a render. A placed component or a used template with no manifest or template in the pack is a problem.
    let forSpecs (specJsons: string list) (manifestJsons: string list) (templateJsons: string list) : Result<string, string list> =
        let needs =
            specJsons |> List.map (fun s -> try Ok(specNeeds s) with :? JsonException as e -> Error $"a spec is not valid JSON: {e.Message}")
        let specErrors = [ for n in needs do match n with | Error e -> yield e | _ -> () ]
        let placed = [ for n in needs do match n with | Ok(c, _) -> yield! c | _ -> () ] |> List.distinct
        let templates = [ for n in needs do match n with | Ok(_, Some t) -> yield t | _ -> () ] |> List.distinct
        let pick (needed: string list) (all: string list) (what: string) (where: string) =
            let found = all |> List.choose (fun j -> nameOf j |> Option.filter (fun n -> List.contains n needed) |> Option.map (fun n -> n, j))
            let missing = needed |> List.filter (fun n -> not (found |> List.exists (fun (f, _) -> f = n)))
            (found |> List.map snd), [ for m in missing -> $"{what} '{m}' is used by the spec but the pack has none ({where})" ]
        let comps, missingComps = pick placed manifestJsons "component" "ui/pack/components"
        let tpls, missingTpls = pick templates templateJsons "template" "ui/pack/templates"
        let problems = specErrors @ missingComps @ missingTpls
        if not problems.IsEmpty then Error problems else generate comps tpls

/// The implementer's view of the UI contract: where each bound screen's frozen inputs sit in the worktree, and which layout the page uses.
[<RequireQualifiedAccess>]
module UiBrief =

    /// The template's `layout` as (import, export), or None when it has none (a plain layout) or the text is not a template.
    let layoutOf (templateJson: string) : (string * string) option =
        try
            use d = JsonDocument.Parse templateJson
            match d.RootElement.TryGetProperty "layout" with
            | true, l when l.ValueKind = JsonValueKind.Object ->
                match l.TryGetProperty "import", l.TryGetProperty "export" with
                | (true, i), (true, e) when i.ValueKind = JsonValueKind.String && e.ValueKind = JsonValueKind.String -> Some(i.GetString(), e.GetString())
                | _ -> None
            | _ -> None
        with :? JsonException -> None

    let private fileName (p: string) = p.Replace('\\', '/').Split('/') |> Array.last

    /// The brief section for the screens a task owns; None for no screens, so a task without one keeps the brief it always had.
    let section (screens: UiScreen list) : string option =
        if List.isEmpty screens then None
        else
            let sb = StringBuilder()
            sb.AppendLine("## UI contract for the screens you own (read-only inputs; the Factory writes them and you cannot change them)") |> ignore
            for s in screens do
                sb.AppendLine().AppendLine($"### Screen `{s.Screen}`") |> ignore
                sb.AppendLine($"- Page: `{s.File}`, component `{s.Component}` (a named export, or the default export).") |> ignore
                sb.AppendLine($"- Spec: `ui-contract/specs/{s.Screen}.json`") |> ignore
                sb.AppendLine($"- Template: `ui-contract/templates/{fileName s.Template.Path}`") |> ignore
                let manifests = s.Components |> List.map (fun c -> $"`ui-contract/manifests/{fileName c.Path}`")
                let joined = String.Join(", ", manifests)
                if not manifests.IsEmpty then sb.AppendLine($"- Component manifests: {joined}") |> ignore
                match layoutOf s.Template.Text with
                | Some(i, e) ->
                    let how = if e = "default" then "its default export" else $"its export `{e}`"
                    sb.AppendLine($"- Layout: the template has a `layout`. The page imports `{i}` and uses {how} as the layout, passing each slot as a prop of the same name.") |> ignore
                | None ->
                    sb.AppendLine("- Layout: the template has no `layout`. Put the top-level slots in template order inside a plain unstyled `<div>`; do not add a layout component of your own.") |> ignore
            // Prompt context, not a gate: the machine is given verbatim so the page's states and events are the spec's.
            for s in screens do
                match s.Machine with
                | Some m ->
                    sb.AppendLine().AppendLine($"### State machine of screen `{s.Screen}`") |> ignore
                    sb.AppendLine("Implement this screen with `useMachine(createMachine(machine))` from `@xstate/react`, using the machine below as written (XState v5), so the page's states and events are the spec's. "
                                  + "Wire each event to the control named in `machine.states[state].meta.events[EVENT].on` (a `click`, `fill` or `select` locator is a role and an accessible name; an `event` trigger is a request outcome, not a control). "
                                  + "Show which state the machine is in through what the page renders. The Factory's path tests (`ui-contract/tests/*.paths.page.test.tsx`) walk it.") |> ignore
                    sb.AppendLine("```json").AppendLine(m).AppendLine("```") |> ignore
                | None -> ()
            sb.AppendLine().AppendLine("If `ui-contract/setup.tsx` (or `.jsx`) exists, it already wraps the page in every test: do not add a theme, router or other wrapper of your own around the page.") |> ignore
            Some(sb.ToString())
