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

    /// The roles an overlay's outermost element needs, by mode. One wording, shared by the page's rules below and by the brief of the task
    /// that builds the popup (`UiPageBrief`); the page walk finds a popup by these roles (`popupSelector` of the generated path test).
    let modalRoles = "`role=\"dialog\"` with `aria-modal=\"true\"`"
    let anchoredRoles = "`role=\"menu\"`, or `listbox` or `dialog`"

    /// How the page gets its machine: the JSON below, run with XState (`Library`); a generated file (`GeneratedFile`: the path); or the JSON as a
    /// description only, because the repo has no XState (`NoLibrary`: build the same states and events with what the repo already uses).
    type MachineSource =
        | Library
        | GeneratedFile of string
        | NoLibrary

    /// What the implementer must do for a page that hosts new-style overlays (designc docs/ui-state-graph.md "Overlays"). The Factory's generated
    /// path tests check each of these (`UiOverlayPathTest`): the rules here and the checks there are the same list.
    let overlayRulesPlaced (source: MachineSource) (placed: (string * string * string) list) (overlays: string list) : string =
        let where =
            let old = "They may be in the page's file or in a component file beside it that the page imports; the file-size limit applies to either."
            let placedNames = placed |> List.map (fun (o, _, _) -> o)
            let rest = overlays |> List.filter (fun o -> not (List.contains o placedNames))
            if placed.IsEmpty then old
            else
                let each = String.Join("; ", placed |> List.map (fun (o, c, f) -> $"`{c}` of overlay `{o}` is in `{f}`"))
                let head = $"{each}. Import it from there, do not build it in the page's file."
                if rest.IsEmpty then head
                else head + " " + String.Join(", ", rest |> List.map (fun o -> $"`{o}`")) + " " + (old.Replace("They may", "may"))
        let names = String.Join(", ", overlays |> List.map (fun o -> $"`{o}`"))
        let hosts, fromRule, dismiss =
            match source with
            | Library ->
                $"This page hosts the overlays {names}. The machine below is ONE machine for the page and its overlays (`type: parallel`, regions `page` and `overlay`): use it for both, with a single `useMachine(createMachine(machine))` in the page, and do not write a machine or a `useMachine` of your own for an overlay.",
                "- Enforce `from`: an event in `machine.states.overlay.states.closed.meta.events[KEY].from` (when it lists page states) opens the overlay ONLY in those page states. Plain JSON cannot guard it, so do not send the event, or do not show the control, in any other page state.",
                "- Escape and a click outside change nothing and have no transition in the spec: the machine below has one added event, `DISMISS`, on every overlay state (to `closed`). Send it for Escape and for a click outside; the spec's own Cancel is its own event."
            | GeneratedFile file ->
                $"This page hosts the overlays {names}. The machine in `{file}` is ONE machine for the page and its overlays (`type: parallel`, regions `page` and `overlay`): use it for both, with a single `useMachine(machine)` in the page, and do not write a machine or a `useMachine` of your own for an overlay.",
                "- Enforce `from`: the export `openFrom` maps an overlay-opening event to the page states it may open from. When the event is listed there, send it, and show its control, ONLY in those page states; a machine cannot guard it.",
                "- Escape and a click outside change nothing and have no transition in the spec: the machine in the file has one added event, `DISMISS`, on every overlay state (to `closed`). Send it for Escape and for a click outside; the spec's own Cancel is its own event."
            | NoLibrary ->
                $"This page hosts the overlays {names}. The machine below describes ONE machine for the page and its overlays (`type: parallel`, regions `page` and `overlay`): build it as ONE state owner in the page (one `useReducer`, or the state the repo already uses), holding the page state and the overlay state together, and do not give an overlay a state owner of its own. Do not add or import XState.",
                "- Enforce `from`: an event in `machine.states.overlay.states.closed.meta.events[KEY].from` (when it lists page states) opens the overlay ONLY in those page states. The JSON cannot guard it, so guard it in the page's own state logic: ignore the event, or do not show the control, in any other page state.",
                "- Escape and a click outside change nothing and have no transition in the spec: the machine below has one added event, `DISMISS`, on every overlay state (to `closed`). Handle it for Escape and for a click outside, moving the overlay to `closed`; the spec's own Cancel is its own event."
        String.Join("\n", [
            hosts
            "- Render each overlay from the `overlay` region: when the machine is in `overlay.<overlay screen>/<state>`, show that overlay (its spec's slots and states) over the page; when it is in `overlay.closed`, show none. Overlay events are named `<overlay screen>/<EVENT>`; opening from the page is the placement's click event."
            fromRule
            dismiss
            $"- A `modal` overlay (`meta.mode`) renders {modalRoles}, moves focus inside it when it opens and keeps focus inside (Tab and Shift+Tab wrap), makes the page behind inert, and closes on Escape and on Cancel, both without changing anything."
            $"- An `anchored` overlay renders a popup under its anchor ({anchoredRoles}); a click outside it closes it without changing anything."
            (match source with
             | GeneratedFile _ -> "- A page state listed in the export `unsavedStates` (`meta.unsaved: true`) registers a `beforeunload` handler while the page is in it (call `event.preventDefault()` and set `event.returnValue`), and removes it when the page leaves that state. A page state that is not unsaved must not warn."
             | _ -> "- A page state with `meta.unsaved: true` registers a `beforeunload` handler while the page is in it (call `event.preventDefault()` and set `event.returnValue`), and removes it when the page leaves that state. A page state that is not unsaved must not warn.")
            "- An overlay transition with `sends` makes the page handle that event (the page's transitions on it are already in the machine); `closes: true` closes the overlay after it. Only a transition that commits (the page state's pending request, e.g. Save) sends a write request: staging, Apply, Cancel and Revert change the machine's state and what is shown, and never call the API."
            (match source with
             | NoLibrary -> $"- The overlay screens' own specs (below) are components the page renders. {where} They are not pages: do not give them a route or a state owner of their own, and the page still owns the one state."
             | _ -> $"- The overlay screens' own specs (below) are components the page renders. {where} They are not pages: do not give them a route or a machine of their own, and the page still owns the one machine and `useMachine`.")
        ])

    let overlayRulesIn (source: MachineSource) (overlays: string list) : string = overlayRulesPlaced source [] overlays

    /// `generated`: the path of the machine file the Factory wrote (`UiMachineFile`); the same rules, told about that file instead of the machine text.
    let overlayRulesFor (generated: string option) (overlays: string list) : string =
        overlayRulesIn (match generated with Some f -> GeneratedFile f | None -> Library) overlays

    let overlayRules (overlays: string list) : string = overlayRulesFor None overlays

    /// The hosted overlays that have a decided file (`Layout.Place`), as (screen, component, file).
    let placedOverlays (all: UiScreen list) (overlays: string list) : (string * string * string) list =
        overlays |> List.choose (fun o ->
            all |> List.tryFind (fun x -> x.Screen = o)
            |> Option.bind (fun x -> x.Layout |> Option.bind (fun l -> l.Place) |> Option.map (fun f -> o, x.Component, f)))

    /// Escape and a click outside an overlay change nothing, so the spec has no transition for them and designc's machine has no event. The
    /// brief adds one, `DISMISS`, to every overlay state that lacks it (`overlay.<state>.on.DISMISS = "closed"`), so the page still has one
    /// machine and can close an overlay through it. Anything that is not a combined machine comes back as it was.
    let withDismiss (machineJson: string) : string =
        try
            match System.Text.Json.Nodes.JsonNode.Parse machineJson with
            | :? System.Text.Json.Nodes.JsonObject as root ->
                match root["states"] with
                | :? System.Text.Json.Nodes.JsonObject as regions ->
                    match regions["overlay"] with
                    | :? System.Text.Json.Nodes.JsonObject as overlay ->
                        match overlay["states"] with
                        | :? System.Text.Json.Nodes.JsonObject as states ->
                            for KeyValue(name, st) in Seq.toList states do
                                if name <> "closed" then
                                    match st with
                                    | :? System.Text.Json.Nodes.JsonObject as o ->
                                        let on =
                                            match o["on"] with
                                            | :? System.Text.Json.Nodes.JsonObject as x -> x
                                            | _ ->
                                                let x = System.Text.Json.Nodes.JsonObject()
                                                o["on"] <- x
                                                x
                                        if not (on.ContainsKey "DISMISS") then on["DISMISS"] <- System.Text.Json.Nodes.JsonValue.Create "closed"
                                    | _ -> ()
                            root.ToJsonString(JsonSerializerOptions(WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping))
                        | _ -> machineJson
                    | _ -> machineJson
                | _ -> machineJson
            | _ -> machineJson
        with :? JsonException -> machineJson

    let private overlayScreenLine (host: UiScreen) (o: UiScreen) =
        let manifests = String.Join(", ", o.Components |> List.map (fun c -> $"`ui-contract/manifests/{fileName c.Path}`"))
        $"- Overlay `{o.Screen}` (component `{o.Component}`, rendered by the page `{host.File}`): spec `ui-contract/specs/{o.Screen}.json`, template `ui-contract/templates/{fileName o.Template.Path}`" + (if manifests = "" then "" else $", manifests {manifests}") + "."

    /// `all` is every screen of the handover: the overlay screens a page hosts are looked up there.
    let sectionWith (all: UiScreen list) (screens: UiScreen list) : string option =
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
            // Overlay screens a page hosts are listed under the page, not as pages of their own.
            for s in screens do
                if not s.Overlays.IsEmpty then
                    sb.AppendLine().AppendLine($"### Overlays of screen `{s.Screen}`") |> ignore
                    for o in s.Overlays do
                        match all |> List.tryFind (fun x -> x.Screen = o) with
                        | Some os -> sb.AppendLine(overlayScreenLine s os) |> ignore
                        | None -> sb.AppendLine($"- Overlay `{o}` (spec `ui-contract/specs/{o}.json`).") |> ignore
            // Prompt context, not a gate: the machine is given verbatim so the page's states and events are the spec's.
            for s in screens do
                match s.Machine with
                | Some _ when s.MachineFile.IsSome ->
                    let file = s.MachineFile.Value
                    let combined = not s.Overlays.IsEmpty
                    sb.AppendLine().AppendLine($"### State machine of screen `{s.Screen}`" + (if combined then " (page and overlays)" else "")) |> ignore
                    sb.AppendLine($"The Factory wrote this screen's state machine (XState v5) from the approved design, as `{file}`, beside the page. Import it, never copy or edit it: you cannot write that file, and the page check fails a page that does not import it or that builds a machine of its own (`createMachine`) in the page or in a file it imports. "
                                  + "Use `import { machine } from \"./" + (let n = file.Substring(file.LastIndexOf '/' + 1) in if n.EndsWith ".ts" then n.Substring(0, n.Length - 3) else n) + "\"` and `useMachine(machine)` from `@xstate/react`, so the page's states and events are the spec's. "
                                  + (if combined then "Wire each event to the control named in `meta.events[EVENT].on` of its state" else "Wire each event to the control named in `machine.states[state].meta.events[EVENT].on`")
                                  + " (a `click`, `fill` or `select` locator is a role and an accessible name; an `event` trigger is a request outcome, not a control). "
                                  + "Show the state the machine is in through what the page renders. The Factory's path tests (`ui-contract/tests/*.paths.page.test.tsx`) walk it" + (if combined then " in pairs `page|overlay`, also acting on the overlay's controls." else ".")) |> ignore
                    sb.AppendLine("The file also exports `unsavedStates` (the page states that hold unsaved changes), `errorText` (the text each page state shows as its error, by page state) and `openFrom` (the page states each overlay-opening event may open from).") |> ignore
                    if combined then sb.AppendLine(overlayRulesPlaced (match s.MachineFile with Some f -> GeneratedFile f | None -> Library) (placedOverlays all s.Overlays) s.Overlays) |> ignore
                | Some m when (match s.MachineInfo with Some i -> i.NoLibrary | None -> false) ->
                    // The repo has no XState: the machine is the description of the behaviour, built with what the repo already uses.
                    let combined = not s.Overlays.IsEmpty
                    sb.AppendLine().AppendLine($"### State machine of screen `{s.Screen}`" + (if combined then " (page and overlays)" else "")) |> ignore
                    sb.AppendLine("This repo does not use XState: do not add it, and do not import `xstate` or `@xstate/react`. Build the same states and events with what the repo already uses (for example `useReducer` or `useState`); the machine below is the description of the behaviour, so the page's states and events are the spec's. "
                                  + (if combined then "Wire each event to the control named in `meta.events[EVENT].on` of its state" else "Wire each event to the control named in `machine.states[state].meta.events[EVENT].on`")
                                  + " (a `click`, `fill` or `select` locator is a role and an accessible name; an `event` trigger is a request outcome, not a control). "
                                  + "Show the state you are in through what the page renders. The Factory's path tests (`ui-contract/tests/*.paths.page.test.tsx`) walk it" + (if combined then " in pairs `page|overlay`, also acting on the overlay's controls." else ".")) |> ignore
                    if combined then sb.AppendLine(overlayRulesPlaced NoLibrary (placedOverlays all s.Overlays) s.Overlays) |> ignore
                    sb.AppendLine("```json").AppendLine(if combined then withDismiss m else m).AppendLine("```") |> ignore
                | Some m when not s.Overlays.IsEmpty ->
                    sb.AppendLine().AppendLine($"### State machine of screen `{s.Screen}` (page and overlays)") |> ignore
                    sb.AppendLine("Implement this screen with `useMachine(createMachine(machine))` from `@xstate/react`, using the machine below as written (XState v5), so the page's states and events are the spec's. "
                                  + "Wire each event to the control named in `meta.events[EVENT].on` of its state (a `click`, `fill` or `select` locator is a role and an accessible name; an `event` trigger is a request outcome, not a control). "
                                  + "Show the state the machine is in through what the page renders. The Factory's path tests (`ui-contract/tests/*.paths.page.test.tsx`) walk it in pairs `page|overlay`, also acting on the overlay's controls.") |> ignore
                    sb.AppendLine(overlayRulesPlaced Library (placedOverlays all s.Overlays) s.Overlays) |> ignore
                    sb.AppendLine("```json").AppendLine(withDismiss m).AppendLine("```") |> ignore
                | Some m ->
                    sb.AppendLine().AppendLine($"### State machine of screen `{s.Screen}`") |> ignore
                    sb.AppendLine("Implement this screen with `useMachine(createMachine(machine))` from `@xstate/react`, using the machine below as written (XState v5), so the page's states and events are the spec's. "
                                  + "Wire each event to the control named in `machine.states[state].meta.events[EVENT].on` (a `click`, `fill` or `select` locator is a role and an accessible name; an `event` trigger is a request outcome, not a control). "
                                  + "Show which state the machine is in through what the page renders. The Factory's path tests (`ui-contract/tests/*.paths.page.test.tsx`) walk it.") |> ignore
                    sb.AppendLine("```json").AppendLine(m).AppendLine("```") |> ignore
                | None -> ()
            sb.AppendLine().AppendLine("If `ui-contract/setup.tsx` (or `.jsx`) exists, it already wraps the page in every test: do not add a theme, router or other wrapper of your own around the page.") |> ignore
            Some(sb.ToString())

    /// The brief section for the screens a task owns; None for no screens, so a task without one keeps the brief it always had.
    let section (screens: UiScreen list) : string option = sectionWith screens screens
