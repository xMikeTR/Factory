namespace Factory.Core

open System
open System.Text.Json
open System.Text.RegularExpressions

/// One way a page departs from its spec, by rule name. Detail names ids and tags, never sample values.
type UiCodeProblem = { Rule: string; Detail: string }

/// A port of the kit's tools/check-code.ts: static, regex-level, cheap. The page tests catch what this cannot.
[<RequireQualifiedAccess>]
module UiCodeCheck =

    let private props (e: JsonElement) (name: string) =
        match e.TryGetProperty name with
        | true, v -> Some v
        | _ -> None

    let private str (e: JsonElement) (name: string) =
        match props e name with
        | Some v when v.ValueKind = JsonValueKind.String -> Some(v.GetString())
        | _ -> None

    /// placement id -> component, from every slot of the spec.
    let private placements (spec: JsonElement) =
        match props spec "slots" with
        | Some slots when slots.ValueKind = JsonValueKind.Object ->
            [ for slot in slots.EnumerateObject() do
                  if slot.Value.ValueKind = JsonValueKind.Array then
                      for p in slot.Value.EnumerateArray() do
                          match str p "id", str p "component" with
                          | Some id, Some c -> yield id, c
                          | _ -> () ]
        | _ -> []

    /// The placement ids a spec asks the page to carry.
    let placementIds (specJson: string) : string list =
        use spec = JsonDocument.Parse specJson
        placements spec.RootElement |> List.map fst |> List.distinct

    let check (specJson: string) (manifestJsons: string list) (code: string) : UiCodeProblem list =
        use spec = JsonDocument.Parse specJson
        let manifests =
            manifestJsons
            |> List.map (fun m ->
                use d = JsonDocument.Parse m
                str d.RootElement "name" |> Option.defaultValue "", str d.RootElement "import" |> Option.defaultValue "", str d.RootElement "export")
        let allowed = manifests |> List.map (fun (_, m, _) -> m) |> List.distinct
        let catalogued = manifests |> List.map (fun (n, _, _) -> n) |> Set.ofList
        let expected = placements spec.RootElement
        let problems = ResizeArray<UiCodeProblem>()
        let add rule detail = problems.Add { Rule = rule; Detail = detail }

        let found = Collections.Generic.Dictionary<string, string>()
        let tags = Regex.Matches(code, @"<([A-Za-z][A-Za-z0-9.]*)\b") |> Seq.toList
        for m in Regex.Matches(code, """data-ui-id=\{?["']([\w-]+)["']\}?""") do
            let tag = tags |> List.filter (fun t -> t.Index < m.Index) |> List.tryLast |> Option.map (fun t -> t.Groups[1].Value) |> Option.defaultValue "?"
            let id = m.Groups[1].Value
            if found.ContainsKey id then add "duplicate-id" $"duplicate data-ui-id '{id}'" else found[id] <- tag
        for (id, comp) in expected do
            match found.TryGetValue id with
            | true, tag when tag <> comp -> add "placement-component" $"'{id}' should be <{comp}>, code has <{tag}>"
            | true, _ -> ()
            | _ -> add "placement-missing" $"spec placement '{id}' ({comp}) has no element with data-ui-id=\"{id}\""
        let known = expected |> List.map fst |> Set.ofList
        for kv in found do
            if not (known.Contains kv.Key) then add "unspecified-id" $"<{kv.Value} data-ui-id=\"{kv.Key}\"> is not in the spec"

        // Value imports as (local name, imported export, module); export None is the default export.
        // Type-only imports (`import type`, inline `type X`) bring no component. Namespace imports are not read.
        let imports =
            [ for m in Regex.Matches(code, """import\s+(type\s+)?(?:([A-Za-z_$][\w$]*)\s*,?\s*)?(?:\{([^}]*)\})?\s*from\s*["']([^"']+)["']""") do
                  if not m.Groups[1].Success then
                      let md = m.Groups[4].Value
                      if m.Groups[2].Success then yield m.Groups[2].Value, None, md
                      if m.Groups[3].Success then
                          for n in m.Groups[3].Value.Split(',') do
                              let n = n.Trim()
                              if n <> "" && not (Regex.IsMatch(n, @"^type\s")) then
                                  let parts = Regex.Split(n, @"\s+as\s+")
                                  let exp = parts[0].Trim()
                                  yield (Array.last parts).Trim(), (if exp = "default" then None else Some exp), md ]
        let used = Regex.Matches(code, @"<([A-Z][A-Za-z0-9]*)\b") |> Seq.map (fun m -> m.Groups[1].Value) |> Seq.distinct |> Seq.toList
        for tag in used do
            let ownManifests = manifests |> List.filter (fun (n, _, _) -> n = tag)
            let own = ownManifests |> List.map (fun (_, m, _) -> m) |> List.distinct
            for (_, exp, md) in imports |> List.filter (fun (l, _, _) -> l = tag) do
                if catalogued.Contains tag then
                    if not (List.contains md own) then
                        let expectedMods = String.Join(" | ", own)
                        add "import" $"{tag} imported from '{md}', expected {expectedMods}"
                    else
                        // `export` on the manifest says how the module exports the component. Absent stays lenient (default or named both pass).
                        let declared = ownManifests |> List.tryPick (fun (_, m, e) -> if m = md then e else None)
                        match exp, declared with
                        | Some _, Some "default" -> add "import" $"<{tag}> is the default export of '{md}' (manifest export: default) but is imported by name"
                        | None, Some "named" -> add "import" $"<{tag}> is a named export of '{md}' (manifest export: named) but is imported as a default"
                        | Some e, _ when e <> tag -> add "import" $"<{tag}> is the export '{e}' imported as {tag} from '{md}', not {tag}"
                        | _ -> ()
                elif List.contains md allowed then
                    add "uncatalogued" $"<{tag}> comes from the UI library but has no approved manifest"
        let raws = Regex.Matches(code, @"<(button|table|input|select|h[1-6])\b") |> Seq.map (fun m -> m.Groups[1].Value) |> Seq.distinct |> Seq.toList
        if not raws.IsEmpty then add "raw-element" ("raw elements: <" + String.Join(">, <", raws) + ">")
        if Regex.IsMatch(code, @"style=\{\{") then add "inline-style" "inline style={{...}} found"
        let rawValues =
            Regex.Matches(code, """["'`](\d+(?:\.\d+)?px|#[0-9a-fA-F]{3,8}|rgba?\([^)]*\))["'`]""")
            |> Seq.map (fun m -> m.Groups[1].Value) |> Seq.distinct |> Seq.toList
        if not rawValues.IsEmpty then add "raw-value" "raw design values in the page: use tokens"
        List.ofSeq problems

/// The screen's states in spec order.
[<RequireQualifiedAccess>]
module UiSpecStates =
    let ofSpec (specJson: string) : string list =
        use d = JsonDocument.Parse specJson
        match d.RootElement.TryGetProperty "states" with
        | true, s when s.ValueKind = JsonValueKind.Object -> [ for p in s.EnumerateObject() -> p.Name ]
        | _ -> []

/// The approved files the page is judged against must be byte-for-byte what was seeded.
[<RequireQualifiedAccess>]
module UiBaseline =
    /// A new picture, or a new app registry or setup file, changes what "correct" means, so adding one counts as drift too.
    let private guarded (path: string) =
        path.StartsWith "ui-contract/previews/" || path.StartsWith "ui-contract/registry." || path.StartsWith "ui-contract/setup."

    /// baseline and current map repo-relative path to sha256. Added files count only under previews:
    /// a new baseline PNG is a way to make a failing screenshot pass.
    let drift (baseline: Map<string, string>) (current: Map<string, string>) : string list =
        [ for KeyValue(p, h) in baseline do
              match Map.tryFind p current with
              | None -> yield $"missing: {p}"
              | Some h2 when h2 <> h -> yield $"modified: {p}"
              | _ -> ()
          for KeyValue(p, _) in current do
              if guarded p && not (baseline.ContainsKey p) then yield $"added: {p}" ]

/// A state that only a user-triggered request failing can reach (`failed` after a save: pending write, then the request fails). A page that is faithful to the
/// machine shows such a state only after that request failed, so mounting it with a failing GET (as the kit's `handlersFor` does for a load
/// failure) shows the load-failure state instead and no faithful page can pass. This module decides, from the spec and the machine's paths, how a
/// generated test reaches a state: by mounting it (today's way, every state reached by a load), by driving the real steps and making the write
/// fail, or not at all (a step that is not a control and not a request outcome: it cannot be driven, and the test says so as `could_not_run`).
[<RequireQualifiedAccess>]
module UiDrive =
    type Reach =
        /// Serve the state's data and mount the page in it.
        | Mount
        /// Mount in `MountState` (the loaded page), act `Steps` (clicks, fills, selects) and let the write they send fail.
        | Drive of MountState: string * Steps: UiPathStep list
        /// The state cannot be reached from what the handover says: the message is the whole `could_not_run` reason.
        | CannotRun of string

    let private kindOf (on: string) =
        try
            use d = JsonDocument.Parse on
            match d.RootElement.EnumerateObject() |> Seq.tryHead with
            | Some p -> p.Name
            | None -> ""
        with :? JsonException -> ""

    /// A combined page + overlay machine names a state `page|overlay`; the spec's states are the page's, so every state is read as its page part.
    let private pageOf (state: string) = state.Split('|')[0]

    let isEvent (st: UiPathStep) = kindOf st.On = "event"
    let private isClick (st: UiPathStep) = kindOf st.On = "click"

    let private listed (specJson: string) (state: string) (key: string) =
        try
            use d = JsonDocument.Parse specJson
            match d.RootElement.TryGetProperty "states" with
            | true, sts ->
                match sts.TryGetProperty state with
                | true, st ->
                    match st.TryGetProperty key with
                    | true, a when a.ValueKind = JsonValueKind.Array -> a.GetArrayLength() > 0
                    | _ -> false
                | _ -> false
            | _ -> false
        with :? JsonException -> false

    let private pending specJson state = listed specJson state "pending"
    let isFault specJson state = listed specJson state "failed"

    /// The steps up to and including the first one that arrives at `state`; where that goes through a control with no data, a route that has some (UiRoutes).
    let private prefix (ctx: RouteCtx) (paths: UiPath list) (state: string) : UiPathStep list option = UiRoutes.routeTo ctx paths state

    let private cannot (state: string) (st: UiPathStep) =
        CannotRun(
            $"could_not_run: state '{state}' is reached by a failing write, but the path to it passes through event '{st.Event}' ({st.From} -> {st.To}), "
            + "which has no control and is not a request outcome, so the Factory cannot drive the page there. "
            + "In designc give that step a click, fill or select trigger (a locator the page can be driven by), freeze again.")

    /// How a test reaches `state`. Only a state with failed data, whose path commits a write (a click into a state waiting on a request), is driven.
    let reachWith (ctx: RouteCtx) (specJson: string) (paths: UiPath list) (state: string) : Reach =
        if not (isFault specJson state) then Mount
        else
            match prefix ctx paths state with
            | None -> Mount
            | Some steps ->
                if not (steps |> List.exists (fun st -> isClick st && pending specJson (pageOf st.To))) then Mount
                else
                    // The first event out of a waiting initial state is the load: the page is mounted loaded instead.
                    let mountState, rest =
                        match steps with
                        | first :: tail when isEvent first && pending specJson (pageOf first.From) -> pageOf first.To, tail
                        | first :: _ -> pageOf first.From, steps
                        | [] -> state, []
                    let lastIdx = rest.Length - 1
                    match rest |> List.indexed |> List.tryFind (fun (i, st) -> isEvent st && not (i = lastIdx && pending specJson (pageOf st.From))) with
                    | Some(_, st) -> cannot state st
                    | None ->
                        let acts = rest |> List.filter (isEvent >> not)
                        if acts.IsEmpty then Mount else Drive(mountState, acts)

    let reach (specJson: string) (paths: UiPath list) (state: string) : Reach = reachWith UiRoutes.empty specJson paths state

/// The Vitest file the Factory writes into `ui-contract/tests/`: the kit's pageTests, unrolled so each
/// (state, kind) is its own literal-titled test. The report then says which kind failed in which state.
[<RequireQualifiedAccess>]
module UiPageTest =
    let private header = """import React from "react";
import { describe, test, expect, afterEach } from "vitest";
import { page, server } from "vitest/browser";
import { render } from "vitest-browser-react";
import spec from "../specs/@SCREEN@.json";
import { ariaFiles, checkAria, checkPixels, checkPlacements, handlersFor, useWorker } from "../preview/vitest-ui";
@PAGE@

const approvedAria = ariaFiles(import.meta.glob("../previews/**/*.aria.yml", { query: "?raw", import: "default", eager: true }) as Record<string, string>);

type Logged = { method: string; path: string; matched: boolean; body: string | null; status: number | null };

describe("@SCREEN@ page", () => {
  const worker = useWorker();

  // Every request the page makes, matched or not, written to .factory/requests/@SCREEN@/<state>.json for the Factory's request check
  // (it judges the files, this test does not). The body is kept as text so the Factory can shape it; nothing here is committed or ledgered.
  const byId = new Map<string, Logged>();
  const byState: Record<string, Logged[]> = {};
  let current = "";
  let bodies: Promise<unknown>[] = [];
  const note = (matched: boolean) => ({ request, requestId }: any) => {
    const e: Logged = { method: request.method, path: new URL(request.url).pathname, matched, body: null, status: null };
    byId.set(requestId, e);
    (byState[current] ??= []).push(e);
    bodies.push(request.clone().text().then((t: string) => { e.body = t || null; }, () => {}));
  };
  worker.events.on("request:match", note(true));
  worker.events.on("request:unhandled", note(false));
  worker.events.on("response:mocked", ({ response, requestId }: any) => { const e = byId.get(requestId); if (e) e.status = response.status; });
  afterEach(async () => {
    await Promise.all(bodies);
    bodies = [];
    const seen = new Set<string>();
    const rows = (byState[current] ?? []).filter((e) => { const k = JSON.stringify(e); return !seen.has(k) && seen.add(k); });
    await server.commands.writeFile(`.factory/requests/@SCREEN@/${current}.json`, JSON.stringify(rows, null, 1));
  });

  const open = async (state: string) => {
    current = state;
    worker.use(...handlersFor(spec as any, state));
    await render(<div data-testid="ui-root"><Page /></div>);
    await expect.element(page.getByTestId("ui-root")).toBeInTheDocument();
  };
"""
    let private perState = """  test("@S@ aria", async () => { await open("@S@"); await checkAria(spec as any, "@S@", "../previews", approvedAria); });
  test("@S@ pixels", async () => { await open("@S@"); await checkPixels(spec as any, "@S@"); });
  test("@S@ placements", async () => { await open("@S@"); await checkPlacements(spec as any, "@S@"); });
"""

    let text (screen: string) (component': string) (file: string) (states: string list) : string =
        let head = header.Replace("@PAGE@", UiTestParts.pageAndSetup component' file).Replace("@SCREEN@", screen)
        head + String.Join("", states |> List.map (fun s -> perState.Replace("@S@", s))) + "});\n"

    // Only written into a file that reaches a state by driving it (see UiDrive); every other file is exactly what `text` writes.
    let private driver = """
  type On = { event: string } | { click: { role: string; name: string } } | { fill: { role: string; name: string } } | { select: { role: string; name: string } };

  const act = async (on: On) => {
    const verb = "click" in on ? "click" : "fill" in on ? "fill" : "select";
    const { role, name } = (on as any)[verb] as { role: string; name: string };
    const target = page.getByRole(role as any, { name });
    if (verb === "click") { await target.click(); return; }
    // A list control takes its last option; anything else is typed into.
    if (role === "combobox" || role === "listbox" || verb === "select") {
      const options = Array.from((target.element() as HTMLSelectElement).options ?? []).map((o) => o.value);
      await target.selectOptions(options[options.length - 1]);
    } else await target.fill("x");
  };

  // A state only a failing write reaches: mount the loaded page, do what the user does, and make the write request fail with the state's error.
  const drive = async (state: string, mountState: string, steps: { on: On }[]) => {
    current = state;
    let answered!: () => void;
    const written = new Promise<void>((r) => { answered = r; });
    worker.use(
      ...handlersFor(spec as any, mountState),
      http.all("*", ({ request }) => {
        if (request.method === "GET" || request.method === "HEAD") return undefined;
        answered();
        return HttpResponse.json({ error: (spec as any).states[state].error ?? "failed" }, { status: 500 });
      }),
    );
    await render(<div data-testid="ui-root"><Page /></div>);
    await expect.element(page.getByTestId("ui-root")).toBeInTheDocument();
    for (const step of steps) await act(step.on);
    await Promise.race([written, new Promise<void>((_, no) => setTimeout(() => no(new Error("could_not_run: the steps sent no write request, so there was nothing to fail")), 5000))]);
  };
"""

    /// The page test of a screen that has a state machine: `text`, except that a state only a failing write reaches is reached by driving the
    /// real steps (UiDrive) and a state that cannot be reached that way fails as `could_not_run`. Every assertion is the same. Without such a state
    /// the file is `text`'s, byte for byte.
    let textForWith (ctx: RouteCtx) (screen: string) (component': string) (file: string) (states: string list) (specJson: string) (paths: UiPath list) : string =
        let reaches = states |> List.map (fun s -> s, UiDrive.reachWith ctx specJson paths s)
        if reaches |> List.forall (fun (_, r) -> r = UiDrive.Mount) then text screen component' file states
        else
            let head =
                (header.Replace("@PAGE@", UiTestParts.pageAndSetup component' file).Replace("@SCREEN@", screen)
                    .Replace("""import { render } from "vitest-browser-react";""", "import { render } from \"vitest-browser-react\";\nimport { http, HttpResponse } from \"msw\";")) + driver
            let one (state: string) (reach: UiDrive.Reach) =
                let go =
                    match reach with
                    | UiDrive.Mount -> $"await open(\"{state}\");"
                    | UiDrive.Drive(mountState, steps) ->
                        let acts = String.Join(", ", steps |> List.map (fun st -> $"{{ on: {st.On} }}"))
                        $"await drive(\"{state}\", \"{mountState}\", [{acts}]);"
                    | UiDrive.CannotRun why -> "throw new Error(" + JsonSerializer.Serialize(why, JsonSerializerOptions(Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping)) + ");"
                perState.Replace("await open(\"@S@\");", go).Replace("@S@", state)
            head + String.Join("", reaches |> List.map (fun (s, r) -> one s r)) + "});\n"

    let textFor (screen: string) (component': string) (file: string) (states: string list) (specJson: string) (paths: UiPath list) : string =
        textForWith UiRoutes.empty screen component' file states specJson paths

/// The generated path test of a screen with a state machine (docs/ui-state-graph.md, "How the Factory can use them"): one test per
/// `paths` entry, written by the Factory beside the page test and never by an agent. It runs in the same Vitest `ui-page` project
/// (Chromium via the browser provider, the runner image's harness), not Playwright's own runner: that is the harness the page tests
/// already use. A `click`, `fill` or `select` step acts on `getByRole(role, {name})`. An `event` step is not a user action, so the
/// test serves the target state's data (`handlersFor`) and mounts the page again. After every step the screen must show the step's
/// `to` state: the same ARIA check the page test makes against the approved picture of that state.
[<RequireQualifiedAccess>]
module UiPathTest =
    let private header = """import React from "react";
import { describe, test, expect } from "vitest";
import { page } from "vitest/browser";
import { render } from "vitest-browser-react";
import spec from "../specs/@SCREEN@.json";
import { ariaFiles, checkAria, handlersFor, useWorker } from "../preview/vitest-ui";
@PAGE@

const approvedAria = ariaFiles(import.meta.glob("../previews/**/*.aria.yml", { query: "?raw", import: "default", eager: true }) as Record<string, string>);

type On = { event: string } | { click: { role: string; name: string } } | { fill: { role: string; name: string } } | { select: { role: string; name: string } };
type Step = { from: string; event: string; on: On; to: string };
const initial = @INITIAL@;
const paths: { target: string; steps: Step[] }[] = @PATHS@;

describe("@SCREEN@ paths", () => {
  const worker = useWorker();

  const mount = async (state: string) => {
    worker.use(...handlersFor(spec as any, state));
    const view = await render(<div data-testid="ui-root"><Page /></div>);
    await expect.element(page.getByTestId("ui-root")).toBeInTheDocument();
    return view;
  };

  const act = async (on: On) => {
    const verb = "click" in on ? "click" : "fill" in on ? "fill" : "select";
    const { role, name } = (on as any)[verb] as { role: string; name: string };
    const target = page.getByRole(role as any, { name });
    if (verb === "click") { await target.click(); return; }
    // A list control takes its last option; anything else is typed into.
    if (role === "combobox" || role === "listbox" || verb === "select") {
      const options = Array.from((target.element() as HTMLSelectElement).options ?? []).map((o) => o.value);
      await target.selectOptions(options[options.length - 1]);
    } else await target.fill("x");
  };

  const walk = async (steps: Step[]) => {
    let view = await mount(initial);
    await checkAria(spec as any, initial, "../previews", approvedAria);
    for (const step of steps) {
      if ("event" in step.on) { await view.unmount(); view = await mount(step.to); }
      else await act(step.on);
      await checkAria(spec as any, step.to, "../previews", approvedAria);
    }
  };

"""
    /// The title of path `n` (1-based): `path 2: loading > ready`. The Factory reads it back from the Vitest report to name the path.
    let title (n: int) (path: UiPath) : string =
        let states = (match path.Steps with | [] -> [ path.Target ] | first :: _ -> first.From :: (path.Steps |> List.map (fun s -> s.To)))
        $"path {n}: " + String.Join(" > ", states)

    // Relaxed escaping keeps `>` and `'` readable in the test file; quotes, backslashes and control characters are still escaped.
    let private jsOptions = JsonSerializerOptions(Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping)
    let private js (s: string) = JsonSerializer.Serialize(s, jsOptions)

    /// The machine's `initial` state, or None when the machine text has none.
    let initialOf (machineJson: string) : string option =
        try
            use d = JsonDocument.Parse machineJson
            match d.RootElement.TryGetProperty "initial" with
            | true, i when i.ValueKind = JsonValueKind.String -> Some(i.GetString())
            | _ -> None
        with :? JsonException -> None

    /// `text` where the steps walked are `walked` and the titles are those of `paths` (a path rerouted by UiRoutes keeps its name).
    let private textOf (screen: string) (component': string) (file: string) (initial: string) (paths: UiPath list) (walked: UiPath list) : string =
        let paths, titled = walked, paths
        let step (st: UiPathStep) = $"{{ from: {js st.From}, event: {js st.Event}, on: {st.On}, to: {js st.To} }}"
        let one (p: UiPath) =
            let steps = String.Join(", ", p.Steps |> List.map step)
            $"{{ target: {js p.Target}, steps: [{steps}] }}"
        let literal = "[\n" + String.Join("", paths |> List.map (fun p -> "  " + one p + ",\n")) + "]"
        let head = header.Replace("@PAGE@", UiTestParts.pageAndSetup component' file).Replace("@SCREEN@", screen).Replace("@INITIAL@", js initial).Replace("@PATHS@", literal)
        head + String.Join("", titled |> List.mapi (fun i p -> $"  test({js (title (i + 1) p)}, async () => {{ await walk(paths[{i}].steps); }});\n")) + "});\n"

    let text (screen: string) (component': string) (file: string) (initial: string) (paths: UiPath list) : string = textOf screen component' file initial paths paths

    let private failing = """  // A path that ends in a state only a failing write reaches: the load is served, the user's steps are acted, and the write they send fails
  // with the state's error. The step that is the write's outcome is the failure itself, not a remount.
  const walkFailing = async (steps: Step[]) => {
    let answered!: () => void;
    let release!: () => void;
    const written = new Promise<void>((r) => { answered = r; });
    const gate = new Promise<void>((r) => { release = r; });
    const last = steps[steps.length - 1].to;
    worker.use(http.all("*", async ({ request }) => {
      if (request.method === "GET" || request.method === "HEAD") return undefined;
      answered();
      await gate; // the write stays pending (the saving state) until the path reaches its outcome
      return HttpResponse.json({ error: (spec as any).states[last].error ?? "failed" }, { status: 500 });
    }));
    let view = await mount(initial);
    await checkAria(spec as any, initial, "../previews", approvedAria);
    for (const [i, step] of steps.entries()) {
      if ("event" in step.on) {
        if (i === 0) { await view.unmount(); view = await mount(step.to); }
        else { release(); await Promise.race([written, new Promise<void>((_, no) => setTimeout(() => no(new Error("could_not_run: the steps sent no write request, so there was nothing to fail")), 5000))]); }
      } else await act(step.on);
      await checkAria(spec as any, step.to, "../previews", approvedAria);
    }
  };

"""

    /// The path test of a screen with a state machine: `text`, except that a path ending in a state only a failing write reaches (UiDrive) is walked
    /// by driving it, and one that cannot be driven fails as `could_not_run`. Every other path and every assertion is unchanged; without such a path
    /// the file is `text`'s, byte for byte.
    let textForWith (ctx: RouteCtx) (screen: string) (component': string) (file: string) (initial: string) (paths: UiPath list) (specJson: string) : string =
        let reaches = paths |> List.map (fun p -> p, UiDrive.reachWith ctx specJson paths p.Target)
        let plain = textOf screen component' file initial paths (UiRoutes.routed ctx paths)
        if reaches |> List.forall (fun (_, r) -> r = UiDrive.Mount) then plain
        else
            let imported = plain.Replace("""import { render } from "vitest-browser-react";""", "import { render } from \"vitest-browser-react\";\nimport { http, HttpResponse } from \"msw\";")
            let anchor = "  const walk = async (steps: Step[]) => {"
            let withDriver = imported.Replace(anchor, failing + anchor)
            // The path's own prefix is what is driven: a path that reaches the target through the same steps as the first one found.
            let body (i: int) (p: UiPath) (r: UiDrive.Reach) =
                let call =
                    match r with
                    | UiDrive.Mount -> $"await walk(paths[{i}].steps);"
                    | UiDrive.Drive _ -> $"await walkFailing(paths[{i}].steps);"
                    | UiDrive.CannotRun why -> "throw new Error(" + js why + ");"
                $"  test({js (title (i + 1) p)}, async () => {{ {call} }});\n"
            let tests = String.Join("", reaches |> List.mapi (fun i (p, r) -> body i p r))
            let cut = withDriver.IndexOf("  test(\"path 1")
            let cut = if cut < 0 then withDriver.LastIndexOf "});\n" else cut
            withDriver.Substring(0, cut) + tests + "});\n"

    let textFor (screen: string) (component': string) (file: string) (initial: string) (paths: UiPath list) (specJson: string) : string =
        textForWith UiRoutes.empty screen component' file initial paths specJson

/// The generated path test of a page that hosts new-style overlays (designc docs/ui-state-graph.md "Overlays"). The machine is the combined
/// page + overlay machine, so path states are pairs `page|overlay` (`overlay` is `closed` or `<overlay screen>/<state>`). Steps act on the
/// overlay's controls like on any other; the pair shown is checked after every step: overlay closed = the page's approved ARIA tree for the
/// page state and no popup in the page; overlay open = a popup is there and each control the overlay state offers is. On top of the paths,
/// one generated check per overlay state (modal: dialog + aria-modal, focus inside after opening and held on Tab, Escape closes with the page
/// state unchanged; anchored: a click outside closes with the page state unchanged) and one per `unsaved` page state (a cancelable
/// `beforeunload` is prevented in it; the pair check also asserts it is not prevented in a page state that is not unsaved).
[<RequireQualifiedAccess>]
module UiOverlayPathTest =
    type private Overlay = { State: string; Mode: string; Controls: (string * string) list }

    let private jsOptions = JsonSerializerOptions(Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping)
    let private js (s: string) = JsonSerializer.Serialize(s, jsOptions)

    let private regions (d: JsonDocument) =
        match d.RootElement.TryGetProperty "states" with
        | true, st when st.ValueKind = JsonValueKind.Object ->
            match st.TryGetProperty "page", st.TryGetProperty "overlay" with
            | (true, p), (true, o) -> Some(p, o)
            | _ -> None
        | _ -> None

    /// True for a combined page + overlay machine (a parallel machine with `page` and `overlay` regions).
    let isCombined (machineJson: string) : bool =
        try
            use d = JsonDocument.Parse machineJson
            (regions d).IsSome
        with :? JsonException -> false

    /// The pair the machine starts in: the page region's `initial` and the overlay region's (`closed`).
    let initialOf (machineJson: string) : string option =
        try
            use d = JsonDocument.Parse machineJson
            regions d
            |> Option.bind (fun (p, o) ->
                match p.TryGetProperty "initial", o.TryGetProperty "initial" with
                | (true, a), (true, b) when a.ValueKind = JsonValueKind.String && b.ValueKind = JsonValueKind.String -> Some($"{a.GetString()}|{b.GetString()}")
                | _ -> None)
        with :? JsonException -> None

    let private overlays (machineJson: string) : Overlay list =
        use d = JsonDocument.Parse machineJson
        match regions d with
        | None -> []
        | Some(_, o) ->
            match o.TryGetProperty "states" with
            | true, sts when sts.ValueKind = JsonValueKind.Object ->
                [ for st in sts.EnumerateObject() do
                      if st.Name <> "closed" then
                          match st.Value.TryGetProperty "meta" with
                          | true, meta ->
                              let mode = match meta.TryGetProperty "mode" with | true, m when m.ValueKind = JsonValueKind.String -> m.GetString() | _ -> "anchored"
                              let controls =
                                  match meta.TryGetProperty "events" with
                                  | true, evs when evs.ValueKind = JsonValueKind.Object ->
                                      [ for e in evs.EnumerateObject() do
                                            match e.Value.TryGetProperty "on" with
                                            | true, on ->
                                                match on.TryGetProperty "click" with
                                                | true, c ->
                                                    match c.TryGetProperty "role", c.TryGetProperty "name" with
                                                    | (true, r), (true, n) -> yield r.GetString(), n.GetString()
                                                    | _ -> ()
                                                | _ -> ()
                                            | _ -> () ]
                                      |> List.distinct
                                  | _ -> []
                              yield { State = st.Name; Mode = mode; Controls = controls }
                          | _ -> () ]
            | _ -> []

    let private pageStatesWhere (machineJson: string) (flag: JsonElement -> bool) : string list =
        use d = JsonDocument.Parse machineJson
        match regions d with
        | None -> []
        | Some(p, _) ->
            match p.TryGetProperty "states" with
            | true, sts when sts.ValueKind = JsonValueKind.Object ->
                [ for st in sts.EnumerateObject() do
                      match st.Value.TryGetProperty "meta" with
                      | true, m when flag m -> yield st.Name
                      | _ -> () ]
            | _ -> []

    /// The page states the machine marks `unsaved`.
    let unsavedStates (machineJson: string) : string list =
        pageStatesWhere machineJson (fun m -> match m.TryGetProperty "unsaved" with | true, u -> u.ValueKind = JsonValueKind.True | _ -> false)

    /// The page states that wait on a request (`meta.pending` lists them): the only place a step may send a write.
    let pendingStates (machineJson: string) : string list =
        pageStatesWhere machineJson (fun m -> match m.TryGetProperty "pending" with | true, u -> u.ValueKind = JsonValueKind.Array && u.GetArrayLength() > 0 | _ -> false)

    let private header = """import React from "react";
import { describe, test, expect, afterEach } from "vitest";
import { page, userEvent } from "vitest/browser";
import { render } from "vitest-browser-react";
import { http, HttpResponse } from "msw";
import spec from "../specs/@SCREEN@.json";@OVERLAYIMPORTS@
import { ariaFiles, checkAria, handlersFor, useWorker } from "../preview/vitest-ui";
@PAGE@

const approvedAria = ariaFiles(import.meta.glob("../previews/**/*.aria.yml", { query: "?raw", import: "default", eager: true }) as Record<string, string>);

type On = { event: string } | { click: { role: string; name: string } } | { fill: { role: string; name: string } } | { select: { role: string; name: string } };
type Step = { from: string; event: string; on: On; to: string };
type Overlay = { mode: "anchored" | "modal"; controls: { role: string; name: string }[] };
const initial = @INITIAL@;
const paths: { target: string; steps: Step[] }[] = @PATHS@;
const overlays: Record<string, Overlay> = @OVERLAYS@;
const unsavedStates: string[] = @UNSAVED@;
const pendingStates: string[] = @PENDING@;
const popupSelector = "[role=dialog],[role=menu],[role=listbox],[role=alertdialog]";

// Every non-GET request the page sends, so a step can be held to: only a step that commits (arrives at a page state that waits on a request) writes.
const writes: string[] = [];
const realFetch = window.fetch.bind(window);
window.fetch = ((input: RequestInfo | URL, init?: RequestInit) => {
  const method = (init?.method ?? (input instanceof Request ? input.method : "GET")).toUpperCase();
  if (method !== "GET" && method !== "HEAD") writes.push(`${method} ${input instanceof Request ? input.url : String(input)}`);
  return realFetch(input, init);
}) as typeof fetch;

describe("@SCREEN@ paths", () => {
  const worker = useWorker();
  const pairOf = (s: string) => { const [p, o] = s.split("|"); return { page: p, overlay: o ?? "closed" }; };
  const popup = () => document.querySelector(popupSelector) as HTMLElement | null;

  const mount = async (state: string) => {
    worker.use(...handlersFor(spec as any, state)@OVERLAYHANDLERS@);
    const view = await render(<div data-testid="ui-root"><Page /></div>);
    await expect.element(page.getByTestId("ui-root")).toBeInTheDocument();
    return view;
  };

  const act = async (on: On) => {
    const verb = "click" in on ? "click" : "fill" in on ? "fill" : "select";
    const { role, name } = (on as any)[verb] as { role: string; name: string };
    const target = page.getByRole(role as any, { name });
    if (verb === "click") { await target.click(); return; }
    // A list control takes its last option; anything else is typed into.
    if (role === "combobox" || role === "listbox" || verb === "select") {
      const options = Array.from((target.element() as HTMLSelectElement).options ?? []).map((o) => o.value);
      await target.selectOptions(options[options.length - 1]);
    } else await target.fill("x");
  };

  // The pair shown: overlay closed = the page's approved tree and no popup; open = a popup with the controls the overlay state offers.
  const showsPair = async (state: string) => {
    const { page: p, overlay: o } = pairOf(state);
    if (o === "closed") {
      await expect.poll(() => popup() === null, { timeout: 5000, interval: 100 }).toBe(true);
      await checkAria(spec as any, p, "../previews", approvedAria);
    } else {
      const ov = overlays[o];
      if (!ov) throw new Error(`overlay_unknown: no overlay state '${o}' in the machine`);
      await expect.poll(() => popup() !== null, { timeout: 5000, interval: 100 }).toBe(true);
      for (const c of ov.controls) await expect.element(page.getByRole(c.role as any, { name: c.name })).toBeInTheDocument();
    }
    // Leaving the page in an unsaved state must warn; leaving it in any other must not.
    const ev = new Event("beforeunload", { cancelable: true });
    window.dispatchEvent(ev);
    expect(ev.defaultPrevented, `beforeunload in page state '${p}'`).toBe(unsavedStates.includes(p));
  };

  // A write the page sends is held (the page shows its pending state) until the path reaches the step that is its outcome: success or the
  // failure the page state names. A request outcome is not a user action, so it is not a remount; the step before it must have sent the write.
  let held: ((r: Response) => void) | null = null;
  // A write still held when a test ends (a path that stops at a pending state) is answered, or the worker cannot stop.
  afterEach(() => { held?.(new HttpResponse(null, { status: 204 })); held = null; });
  const holdWrites = () => worker.use(http.all("*", ({ request }) => {
    if (request.method === "GET" || request.method === "HEAD") return undefined;
    return new Promise<Response>((res) => { held = res; });
  }));
  const outcome = (to: string) => {
    const st = (spec as any).states[to];
    return st?.failed?.length ? HttpResponse.json({ error: st.error ?? "failed" }, { status: 500 }) : new HttpResponse(null, { status: 204 });
  };

  const walk = async (steps: Step[]) => {
    writes.length = 0;
    held = null;
    holdWrites();
    let view = await mount(pairOf(initial).page);
    await showsPair(initial);
    let committed = false;
    for (const step of steps) {
      writes.length = 0;
      if ("event" in step.on) {
        const to = pairOf(step.to);
        if (to.overlay !== "closed")
          throw new Error(`could_not_run: step '${step.event}' (${step.from} -> ${step.to}) has no control and is not a request outcome, so the Factory cannot open '${to.overlay}' by it. In designc give that step a click, fill or select trigger, freeze again.`);
        if (committed) {
          try { await expect.poll(() => held !== null, { timeout: 5000, interval: 50 }).toBe(true); }
          catch { throw new Error(`could_not_run: step '${step.event}' (${step.from} -> ${step.to}) is a request outcome but the step before it sent no write request, so there was nothing to answer.`); }
          held!(outcome(to.page)); held = null;
        } else { await view.unmount(); view = await mount(to.page); }
      } else await act(step.on);
      committed = !("event" in step.on) && pendingStates.includes(pairOf(step.to).page);
      await showsPair(step.to);
      if (!pendingStates.includes(pairOf(step.to).page))
        expect(writes, `a write request was sent by a step that does not commit (to ${step.to}): staging, Apply, Cancel and Revert only change the screen`).toEqual([]);
    }
  };

  const insidePopup = () => { const el = popup(); return !!el && !!document.activeElement && el.contains(document.activeElement); };
  const lastPair = (steps: Step[]) => pairOf(steps.length ? steps[steps.length - 1].to : initial);
  const open = async (steps: Step[]) => { await walk(steps); await expect.poll(() => popup() !== null).toBe(true); };

  const modalChecks = (state: string, steps: Step[]) => {
    test(`overlay ${state}: dialog role and aria-modal`, async () => {
      await open(steps);
      expect(document.querySelector("[role=dialog][aria-modal=true],[role=alertdialog][aria-modal=true]"), "a modal overlay is role=dialog with aria-modal=true").not.toBeNull();
    });
    test(`overlay ${state}: focus is inside after it opens`, async () => {
      await open(steps);
      await expect.poll(insidePopup, { timeout: 3000 }).toBe(true);
    });
    test(`overlay ${state}: focus stays inside on Tab`, async () => {
      await open(steps);
      await expect.poll(insidePopup, { timeout: 3000 }).toBe(true);
      for (let i = 0; i < overlays[state].controls.length + 3; i++) {
        await userEvent.tab();
        expect(insidePopup(), `focus left the dialog after ${i + 1} Tab presses`).toBe(true);
      }
    });
    test(`overlay ${state}: Escape closes it and the page state is unchanged`, async () => {
      await open(steps);
      await expect.poll(insidePopup, { timeout: 3000 }).toBe(true);
      await userEvent.keyboard("{Escape}");
      await showsPair(`${lastPair(steps).page}|closed`);
    });
  };

  const anchoredChecks = (state: string, steps: Step[]) => {
    test(`overlay ${state}: a click outside closes it and the page state is unchanged`, async () => {
      await open(steps);
      for (const type of ["pointerdown", "mousedown", "pointerup", "mouseup", "click"])
        document.body.dispatchEvent(new MouseEvent(type, { bubbles: true, cancelable: true }));
      await showsPair(`${lastPair(steps).page}|closed`);
    });
  };

  const unsavedCheck = (state: string, steps: Step[]) => {
    test(`unsaved ${state}: leaving the page warns`, async () => {
      await walk(steps);
      const ev = new Event("beforeunload", { cancelable: true });
      window.dispatchEvent(ev);
      expect(ev.defaultPrevented, `a cancelable beforeunload is prevented in page state '${state}'`).toBe(true);
    });
  };

"""

    /// The steps up to and including the first step that arrives at a pair the predicate accepts (none when no path reaches one).
    let private reach (paths: UiPath list) (accept: string -> bool) : UiPathStep list option =
        paths
        |> List.tryPick (fun p ->
            p.Steps
            |> List.tryFindIndex (fun st -> accept st.To)
            |> Option.map (fun i -> List.take (i + 1) p.Steps))

    let private pageOf (pair: string) = pair.Split('|')[0]
    let private overlayOf (pair: string) = match pair.Split('|') with | [| _; o |] -> o | _ -> "closed"

    let private stepsLiteral (steps: UiPathStep list) =
        let step (st: UiPathStep) = $"{{ from: {js st.From}, event: {js st.Event}, on: {st.On}, to: {js st.To} }}"
        "[" + String.Join(", ", steps |> List.map step) + "]"

    /// The test file for a combined machine. Paths are the combined paths of the handover.
    /// `specScreens` are the screens whose spec the handover carries (seeded to `../specs/<screen>.json`): a popup's data is served only for those.
    let textWithRoutes (ctx: RouteCtx) (specScreens: string list) (screen: string) (component': string) (file: string) (machineJson: string) (originals: UiPath list) : string =
        // A path that commits a write through a control with no data walks a route that has some (UiRoutes); its title stays the path's own.
        let paths = UiRoutes.routed ctx originals
        let initial = initialOf machineJson |> Option.defaultValue "|closed"
        let ovs = overlays machineJson
        let unsaved = unsavedStates machineJson
        let one (p: UiPath) = $"{{ target: {js p.Target}, steps: {stepsLiteral p.Steps} }}"
        let literal = "[\n" + String.Join("", paths |> List.map (fun p -> "  " + one p + ",\n")) + "]"
        let ovLiteral =
            "{\n" + String.Join("", ovs |> List.map (fun o ->
                let controls = String.Join(", ", o.Controls |> List.map (fun (r, n) -> $"{{ role: {js r}, name: {js n} }}"))
                $"  {js o.State}: {{ mode: {js o.Mode}, controls: [{controls}] }},\n")) + "}"
        // A popup the page opens reads its own data (its own spec's routes): serve them too, after the page's handlers (the first to match wins), or a step
        // that depends on that data (an Apply that waits for the tag list) can never act.
        let overlayScreens =
            ovs |> List.choose (fun o -> match o.State.IndexOf '/' with | i when i > 0 -> Some(o.State.Substring(0, i), o.State.Substring(i + 1)) | _ -> None)
            |> List.filter (fun (s, _) -> s <> screen && List.contains s specScreens) |> List.distinctBy fst |> List.sortBy fst
        let overlayImports = String.Join("", overlayScreens |> List.mapi (fun i (s, _) -> $"\nimport overlaySpec{i} from \"../specs/{s}.json\";"))
        let overlayHandlers =
            String.Join("", overlayScreens |> List.mapi (fun i (_, st) -> $", ...handlersFor({{ ...overlaySpec{i}, data: overlaySpec{i}.data ?? {{}} }} as any, {js st})"))
        let unsavedLiteral = "[" + String.Join(", ", unsaved |> List.map js) + "]"
        let head =
            header.Replace("@PAGE@", UiTestParts.pageAndSetup component' file).Replace("@OVERLAYIMPORTS@", overlayImports).Replace("@OVERLAYHANDLERS@", overlayHandlers).Replace("@SCREEN@", screen).Replace("@INITIAL@", js initial)
                .Replace("@PATHS@", literal).Replace("@OVERLAYS@", ovLiteral).Replace("@UNSAVED@", unsavedLiteral).Replace("@PENDING@", "[" + String.Join(", ", pendingStates machineJson |> List.map js) + "]")
        let pathTests = String.Join("", originals |> List.mapi (fun i p -> $"  test({js (UiPathTest.title (i + 1) p)}, async () => {{ await walk(paths[{i}].steps); }});\n"))
        let overlayTests =
            String.Join("", ovs |> List.choose (fun o ->
                reach paths (fun pair -> overlayOf pair = o.State)
                |> Option.map (fun steps ->
                    let call = if o.Mode = "modal" then "modalChecks" else "anchoredChecks"
                    $"  {call}({js o.State}, {stepsLiteral steps});\n")))
        let unsavedTests =
            String.Join("", unsaved |> List.choose (fun u ->
                let steps =
                    if pageOf initial = u then Some []
                    else reach paths (fun pair -> pageOf pair = u && overlayOf pair = "closed") |> Option.orElse (reach paths (fun pair -> pageOf pair = u))
                steps |> Option.map (fun st -> $"  unsavedCheck({js u}, {stepsLiteral st});\n")))
        head + "\n" + pathTests + overlayTests + unsavedTests + "});\n"

    let textWith (specScreens: string list) (screen: string) (component': string) (file: string) (machineJson: string) (paths: UiPath list) : string =
        textWithRoutes UiRoutes.empty specScreens screen component' file machineJson paths

    /// `textWith` for a handover that carries no popup specs: nothing of a popup is served.
    let text (screen: string) (component': string) (file: string) (machineJson: string) (paths: UiPath list) : string =
        textWith [] screen component' file machineJson paths

type UiFailure = { State: string; Kind: string; Placement: string option; Detail: string }

/// A scenario test that failed. `Criterion` is the test title, `<scenario id> example <n>`. `Kind` is `body` (a request arrived with a
/// different body), `not_sent` (none arrived) or `could_not_run` (anything else: a locator that never resolved, a render error).
type ScenarioFailure = { Criterion: string; Kind: string }

/// Who a failing screen is blamed on: the tasks that link the element named like the page component, or write the page's file.
/// No task at all is a gap in the plan, reported by the caller, never a reason to blame everyone.
[<RequireQualifiedAccess>]
module UiBlame =
    let tasks (elements: ElementSpec list) (tasks: PlannedTask list) (component': string) (file: string) : string option * TaskId list =
        let element = elements |> List.tryFind (fun e -> e.Name = component')
        let blamed =
            tasks
            |> List.filter (fun t ->
                (element |> Option.exists (fun e -> List.contains e.Id t.Elements))
                || t.Writes |> List.exists (fun w -> PathPattern.matches w file))
            |> List.map (fun t -> t.Id)
        element |> Option.map (fun e -> e.Id.Value), blamed

    /// Does this task write the page file, whatever else it does?
    let writesPage (task: PlannedTask) (file: string) : bool = PageWriters.writes file task

    /// Does this task answer for the page's spec placements? One rule for the gate, the briefs and the plan check: see PageWriters.answerers.
    let answersForPlacements (plan: PlannedTask list) (task: PlannedTask) (file: string) : bool =
        PageWriters.answerers plan file |> List.contains task.Id

/// A path test that failed: `Path` is its title (`path 2: loading > ready`), `Detail` the first line of the failure.
type UiPathFailure = { Path: string; Detail: string }

/// Reads a Vitest JSON report of the generated page test. A failed `<state> placements` test is
/// `placement-missing` when the kit says the element is absent, else `placement-pixels`.
[<RequireQualifiedAccess>]
module UiReport =
    /// (state, kind, status, message) of this screen's tests. A test under another screen's `describe` is not this screen's.
    let private results (screen: string) (reportJson: string) =
        let start = reportJson.IndexOf '{'
        use d = JsonDocument.Parse(if start > 0 then reportJson.Substring start else reportJson)
        let all =
            match d.RootElement.TryGetProperty "testResults" with
            | true, files when files.ValueKind = JsonValueKind.Array ->
                [ for f in files.EnumerateArray() do
                      match f.TryGetProperty "assertionResults" with
                      | true, a -> yield! a.EnumerateArray() |> Seq.map (fun r -> r.Clone())
                      | _ -> () ]
            | _ -> []
        [ for r in all do
              let status = match r.TryGetProperty "status" with | true, s -> s.GetString() | _ -> ""
              let title = match r.TryGetProperty "title" with | true, t -> t.GetString() | _ -> ""
              let ours =
                  match r.TryGetProperty "ancestorTitles" with
                  | true, a when a.ValueKind = JsonValueKind.Array && a.GetArrayLength() > 0 -> a[0].GetString() = screen + " page"
                  | _ -> true
              let i = title.LastIndexOf ' '
              if ours && i > 0 then
                  let msg =
                      match r.TryGetProperty "failureMessages" with
                      | true, m when m.ValueKind = JsonValueKind.Array -> String.Join("\n", [ for x in m.EnumerateArray() -> x.GetString() ])
                      | _ -> ""
                  yield title.Substring(0, i), title.Substring(i + 1), status, msg ]

    /// How many of this screen's tests ran to a verdict (passed or failed): fewer than 3 per state means some never ran.
    let executed (screen: string) (reportJson: string) : int =
        results screen reportJson |> List.filter (fun (_, _, st, _) -> st = "passed" || st = "failed") |> List.length

    /// (title, status, message) of this screen's path tests: the ones under describe `<screen> paths`.
    let private pathResults (screen: string) (reportJson: string) =
        let start = reportJson.IndexOf '{'
        use d = JsonDocument.Parse(if start > 0 then reportJson.Substring start else reportJson)
        match d.RootElement.TryGetProperty "testResults" with
        | true, files when files.ValueKind = JsonValueKind.Array ->
            [ for f in files.EnumerateArray() do
                  match f.TryGetProperty "assertionResults" with
                  | true, a ->
                      for r in a.EnumerateArray() |> Seq.map (fun x -> x.Clone()) do
                          let ours =
                              match r.TryGetProperty "ancestorTitles" with
                              | true, t when t.ValueKind = JsonValueKind.Array && t.GetArrayLength() > 0 -> t[0].GetString() = screen + " paths"
                              | _ -> false
                          if ours then
                              let str (name: string) = match r.TryGetProperty name with | true, v when v.ValueKind = JsonValueKind.String -> v.GetString() | _ -> ""
                              let msg =
                                  match r.TryGetProperty "failureMessages" with
                                  | true, m when m.ValueKind = JsonValueKind.Array -> String.Join("\n", [ for x in m.EnumerateArray() -> x.GetString() ])
                                  | _ -> ""
                              yield str "title", str "status", msg
                  | _ -> () ]
        | _ -> []

    /// How many of this screen's path tests ran to a verdict (passed or failed).
    let pathExecuted (screen: string) (reportJson: string) : int =
        pathResults screen reportJson |> List.filter (fun (_, st, _) -> st = "passed" || st = "failed") |> List.length

    /// The failed path tests of a screen, each named by its path title.
    let pathFailures (screen: string) (reportJson: string) : UiPathFailure list =
        [ for (title, status, msg) in pathResults screen reportJson do
              if status = "failed" then
                  let first = msg.Split('\n') |> Array.tryFind (fun l -> l.Trim() <> "") |> Option.defaultValue "failed"
                  yield { Path = title; Detail = first.Trim() } ]

    /// (title, status, message) of this screen's scenario tests: the ones under describe `<screen> scenarios`.
    let private scenarioResults (screen: string) (reportJson: string) =
        let start = reportJson.IndexOf '{'
        use d = JsonDocument.Parse(if start > 0 then reportJson.Substring start else reportJson)
        match d.RootElement.TryGetProperty "testResults" with
        | true, files when files.ValueKind = JsonValueKind.Array ->
            [ for f in files.EnumerateArray() do
                  match f.TryGetProperty "assertionResults" with
                  | true, a ->
                      for r in a.EnumerateArray() |> Seq.map (fun x -> x.Clone()) do
                          let ours =
                              match r.TryGetProperty "ancestorTitles" with
                              | true, t when t.ValueKind = JsonValueKind.Array && t.GetArrayLength() > 0 -> t[0].GetString() = screen + " scenarios"
                              | _ -> false
                          if ours then
                              let str (name: string) = match r.TryGetProperty name with | true, v when v.ValueKind = JsonValueKind.String -> v.GetString() | _ -> ""
                              let msg =
                                  match r.TryGetProperty "failureMessages" with
                                  | true, m when m.ValueKind = JsonValueKind.Array -> String.Join("\n", [ for x in m.EnumerateArray() -> x.GetString() ])
                                  | _ -> ""
                              yield str "title", str "status", msg
                  | _ -> () ]
        | _ -> []

    /// How many of this screen's scenario tests ran to a verdict (passed or failed).
    let scenarioExecuted (screen: string) (reportJson: string) : int =
        scenarioResults screen reportJson |> List.filter (fun (_, st, _) -> st = "passed" || st = "failed") |> List.length

    /// The failed scenario tests of a screen. A body mismatch is an `expect.poll` toEqual failure; when the poll's value stayed
    /// `undefined` the page never sent the request. Any other failure (a locator that timed out, a throw) is `could_not_run`.
    let scenarioFailures (screen: string) (reportJson: string) : ScenarioFailure list =
        [ for (title, status, msg) in scenarioResults screen reportJson do
              if status = "failed" then
                  let toEqual = msg.Contains "to deeply equal" || msg.Contains "toEqual"
                  let kind =
                      if not toEqual then "could_not_run"
                      elif Regex.IsMatch(msg, @"expected undefined to |^\s*\+\s+undefined\s*$", RegexOptions.Multiline) then "not_sent"
                      else "body"
                  yield { Criterion = title; Kind = kind } ]

    let failures (screen: string) (reportJson: string) : UiFailure list =
        [ for (state, kind, status, msg) in results screen reportJson do
              if status = "failed" then
                  let missing = Regex.Match(msg, "Placement '([a-z0-9-]+)' has no element with data-ui-id")
                  let shot = Regex.Match(msg, $"ui__{Regex.Escape screen}__{Regex.Escape state}__([a-z0-9-]+)")
                  let kind, placement =
                      match kind with
                      | "placements" when missing.Success -> "placement-missing", Some missing.Groups[1].Value
                      | "placements" ->
                          // Vitest names the files it writes `<name>-actual-<browser>-<platform>.png`: the placement id is what comes before that.
                          let id = if shot.Success then Some(Regex.Replace(shot.Groups[1].Value, "(-(actual|expected|diff|reference))?-(chromium|firefox|webkit)-[a-z0-9]+$", "")) else None
                          "placement-pixels", id
                      | k -> k, None
                  yield { State = state; Kind = kind; Placement = placement; Detail = (msg.Split('\n').[0]).Trim() } ]

/// The holdout Vitest file the Factory writes into a SCRATCH copy only (`ui-contract/tests/<screen>.holdout.test.tsx`): the kit's
/// bordereaux.holdout.test.tsx, importing the app's own registry like the page test, with no props (the page defaults them).
/// The sample is read from `ui-contract/holdout/<screen>.json`, which also exists only in the scratch copy.
[<RequireQualifiedAccess>]
module UiHoldoutTest =
    let private template = """import React from "react";
import spec from "../specs/@SCREEN@.json";
import { components, layouts } from "@REGISTRY@";
import { holdoutTests, type Holdout } from "../preview/vitest-ui";
@PAGE@

const manifests = Object.values(import.meta.glob("../manifests/*.json", { eager: true, import: "default" })) as any[];
// A missing file gives no holdout, and holdoutTests then fails every state as could_not_run.
const holdout = (Object.values(import.meta.glob("../holdout/@SCREEN@.json", { eager: true, import: "default" }))[0] ?? {}) as Holdout;

holdoutTests(spec as any, Page, { components, layouts: wrappedAll(layouts), manifests, holdout });
"""

    /// `registryModule` is what the test imports components and layouts from, relative to `ui-contract/tests/`: `../registry` (the app's)
    /// or `../registry.generated` (the Factory's, written beside it in the scratch copy).
    let textFrom (registryModule: string) (screen: string) (component': string) (file: string) : string =
        template.Replace("@PAGE@", UiTestParts.pageAndSetup component' file).Replace("@REGISTRY@", registryModule).Replace("@SCREEN@", screen)

    let text (screen: string) (component': string) (file: string) : string = textFrom "../registry" screen component' file

    // Only written into a file with a state only a failing write reaches (UiDrive). The kit's `holdoutTests` mounts a state from its data alone, so it is
    // given the states that mount, and the driven ones are tested here with the same comparison: the spec rendered with the holdout sample against the
    // page driven there (loaded with the holdout sample, the real steps acted, the write failing). Any error a drive step throws becomes the fixed
    // holdout_failed text: the page was driven the same way by the page test with the visible sample, so a control it lacks or a write it does not send
    // now is the page's doing. Nothing the runner printed (a locator, a tree, a step) is in the message.
    let private drivenPart = """
import { render } from "vitest-browser-react";
import { page, utils } from "vitest/browser";
import { describe, test, expect } from "vitest";
import { http, HttpResponse } from "msw";
import { SpecPreview } from "../preview/SpecPreview";
import { handlersFor, holdoutProblem, useWorker } from "../preview/vitest-ui";

type On = { click: { role: string; name: string } } | { fill: { role: string; name: string } } | { select: { role: string; name: string } };
const driven: Record<string, { mountState: string; steps: { on: On }[] } | { cannot: string }> = @DRIVEN@;
const ariaOf = () => utils.aria.renderAriaTree(utils.aria.generateAriaTree(page.getByTestId("ui-root").element()));
const withHoldout = (s: any, h: Holdout) => ({ ...s, data: Object.fromEntries(Object.entries(s.data).map(([k, d]: [string, any]) => [k, k in h ? { ...d, sample: h[k] } : d])) });

const act = async (on: On) => {
  const verb = "click" in on ? "click" : "fill" in on ? "fill" : "select";
  const { role, name } = (on as any)[verb] as { role: string; name: string };
  const target = page.getByRole(role as any, { name });
  if (verb === "click") { await target.click(); return; }
  // A list control takes its last option; anything else is typed into.
  if (role === "combobox" || role === "listbox" || verb === "select") {
    const options = Array.from((target.element() as HTMLSelectElement).options ?? []).map((o) => o.value);
    await target.selectOptions(options[options.length - 1]);
  } else await target.fill("x");
};

describe(`${spec.screen} holdout`, () => {
  const worker = useWorker();
  const problem = holdoutProblem(spec as any, holdout);
  const drive = async (state: string, mountState: string, steps: { on: On }[]) => {
    const h = withHoldout(spec, holdout);
    const preview = await render(<div data-testid="ui-root"><SpecPreview spec={h} state={state} components={components} layouts={wrappedAll(layouts)} manifests={manifests} /></div>);
    await expect.element(page.getByTestId("ui-root")).toBeInTheDocument();
    const want = ariaOf();
    await preview.unmount();
    let answered!: () => void;
    const written = new Promise<void>((r) => { answered = r; });
    worker.use(
      ...handlersFor(h, mountState),
      http.all("*", ({ request }) => {
        if (request.method === "GET" || request.method === "HEAD") return undefined;
        answered();
        return HttpResponse.json({ error: h.states[state]?.error ?? "failed" }, { status: 500 });
      }),
    );
    await render(<div data-testid="ui-root"><Page /></div>);
    await expect.element(page.getByTestId("ui-root")).toBeInTheDocument();
    for (const step of steps) await act(step.on);
    await Promise.race([written, new Promise<void>((_, no) => setTimeout(() => no(new Error("no write")), 5000))]);
    await expect.poll(ariaOf, { timeout: 5000, interval: 100 }).toBe(want);
  };
  for (const [state, how] of Object.entries(driven)) {
    test(state, async () => {
      if (problem) throw new Error(problem);
      if ("cannot" in how) throw new Error(how.cannot);
      try { await drive(state, how.mountState, how.steps); }
      catch { throw new Error(`holdout_failed: ${spec.screen}/${state}. The page does not render data it was not shown the way the spec says. Details are withheld on purpose.`); }
    });
  }
});
"""

    /// `textFrom`, except that a state only a failing write reaches (UiDrive) is reached by driving the real steps, and one that cannot be reached
    /// that way is a `could_not_run` test. Without such a state the file is `textFrom`'s, byte for byte.
    let textForWith (ctx: RouteCtx) (registryModule: string) (screen: string) (component': string) (file: string) (specJson: string) (paths: UiPath list) : string =
        let states = UiSpecStates.ofSpec specJson
        let reaches = states |> List.map (fun st -> st, UiDrive.reachWith ctx specJson paths st)
        let plain = textFrom registryModule screen component' file
        if reaches |> List.forall (fun (_, r) -> r = UiDrive.Mount) then plain
        else
            let js (x: string) = JsonSerializer.Serialize(x, JsonSerializerOptions(Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping))
            let entry (state: string, r: UiDrive.Reach) =
                match r with
                | UiDrive.Mount -> None
                | UiDrive.Drive(mountState, steps) ->
                    let acts = String.Join(", ", steps |> List.map (fun st -> $"{{ on: {st.On} }}"))
                    Some $"  {js state}: {{ mountState: {js mountState}, steps: [{acts}] }},\n"
                | UiDrive.CannotRun why -> Some $"  {js state}: {{ cannot: {js why} }},\n"
            let driven = "{\n" + String.Join("", reaches |> List.choose entry) + "}"
            let drivenStates = reaches |> List.choose (fun (st, r) -> if r = UiDrive.Mount then None else Some st)
            let only = "[" + String.Join(", ", drivenStates |> List.map js) + "]"
            plain
                .Replace("holdoutTests(spec as any, Page,",
                         $"const drivenStates: string[] = {only};\nconst mountable = {{ ...spec, states: Object.fromEntries(Object.entries(spec.states).filter(([k]) => !drivenStates.includes(k))) }};\nholdoutTests(mountable as any, Page,")
            + drivenPart.Replace("@DRIVEN@", driven)

    let textFor (registryModule: string) (screen: string) (component': string) (file: string) (specJson: string) (paths: UiPath list) : string =
        textForWith UiRoutes.empty registryModule screen component' file specJson paths

type private HoldoutTestVerdict = HPass | HFail | HCannot | HMissing

/// What a holdout run said about one screen.
type HoldoutReading =
    /// Every state matched.
    | HoldoutHeld
    /// These states did not (in spec order). Never more than state names.
    | HoldoutFailedStates of string list
    /// The run says nothing about the page. The text is the Factory's own, never the runner's output.
    | HoldoutCouldNotRun of string

/// Reads a Vitest JSON report of the generated holdout test (describe `<screen> holdout`, one test per state, titled by the state).
/// Nothing the runner printed is ever returned: a failing report can carry the holdout's data, so only state names and fixed text leave.
[<RequireQualifiedAccess>]
module UiHoldoutReport =
    let private failedMessage (m: string) =
        let first = (m.Split('\n').[0]).Trim()
        first.StartsWith "holdout_failed:" || first.StartsWith "Error: holdout_failed:" || first.StartsWith "AssertionError: holdout_failed:"

    let private couldNotMessage (m: string) =
        let first = (m.Split('\n').[0]).Trim()
        first.Contains "could_not_run:"

    let read (screen: string) (states: string list) (reportJson: string) : HoldoutReading =
        let unreadable = HoldoutCouldNotRun "the holdout report could not be read"
        try
            let start = reportJson.IndexOf '{'
            if start < 0 then unreadable
            else
                use d = JsonDocument.Parse(reportJson.Substring start)
                let results =
                    match d.RootElement.TryGetProperty "testResults" with
                    | true, files when files.ValueKind = JsonValueKind.Array ->
                        [ for f in files.EnumerateArray() do
                              match f.TryGetProperty "assertionResults" with
                              | true, a when a.ValueKind = JsonValueKind.Array ->
                                  for (r: JsonElement) in a.EnumerateArray() do
                                      let s (name: string) = match r.TryGetProperty name with | true, v when v.ValueKind = JsonValueKind.String -> v.GetString() | _ -> ""
                                      let ours =
                                          match r.TryGetProperty "ancestorTitles" with
                                          | true, a when a.ValueKind = JsonValueKind.Array && a.GetArrayLength() > 0 -> a[0].GetString() = screen + " holdout"
                                          | _ -> true
                                      let msg =
                                          match r.TryGetProperty "failureMessages" with
                                          | true, m when m.ValueKind = JsonValueKind.Array && m.GetArrayLength() > 0 -> m[0].GetString()
                                          | _ -> ""
                                      if ours then yield s "title", s "status", msg
                              | _ -> () ]
                    | _ -> []
                let byState = results |> List.map (fun (t, st, m) -> t, (st, m)) |> Map.ofList
                let verdict state =
                    match Map.tryFind state byState with
                    | Some("passed", _) -> HPass
                    | Some("failed", m) when couldNotMessage m && not (failedMessage m) -> HCannot
                    | Some("failed", _) -> HFail
                    | _ -> HMissing
                let verdicts = states |> List.map (fun s -> s, verdict s)
                let failed = verdicts |> List.filter (fun (_, v) -> v = HFail) |> List.map fst
                if not failed.IsEmpty then HoldoutFailedStates failed
                elif verdicts |> List.exists (fun (_, v) -> v = HCannot) then
                    HoldoutCouldNotRun "the holdout sample could not be used (it is missing, names data the spec does not declare, or equals the visible sample)"
                elif states.IsEmpty || verdicts |> List.exists (fun (_, v) -> v = HMissing) then
                    HoldoutCouldNotRun $"only some of the {states.Length} holdout tests for '{screen}' ran"
                else HoldoutHeld
        with :? JsonException -> unreadable

    /// The tail of the screen's verify outcome: generated text only, safe for a repair brief and a ledger.
    let tail (screen: string) (reading: HoldoutReading) : string =
        match reading with
        | HoldoutHeld -> $"holdout:{screen} passed"
        | HoldoutFailedStates states -> String.Join("\n", states |> List.map (fun s -> $"holdout_failed: {screen}/{s}"))
        | HoldoutCouldNotRun reason -> "could_not_run: " + reason

/// The retry cap per holdout: the nth failure of one (screen, criterion?) on one work item goes to a person once n > cap.
[<RequireQualifiedAccess>]
module HoldoutCap =
    let exceeded (cap: int) (failures: int) : bool = failures > cap

/// A component `ui.json` marks `status: "planned"` did not exist at the freeze: the build must make it. At proof it must exist as a real,
/// built component, or the screen fails the ui: check (a `code` failure through the existing ui_check_failed path; no decision kind).
[<RequireQualifiedAccess>]
module UiPlanned =

    /// Built means: the app's own `ui-contract/registry.*` names the component, or (the app has none) the worktree's pack has a manifest
    /// of that name that is no longer `planned`. `registryText` is the app registry's text, None when the app has none; `packManifests` are
    /// the worktree's `ui/pack/components/*.json` texts.
    let unbuilt (planned: string list) (registryText: string option) (packManifests: string list) : string list =
        let manifestState (json: string) =
            try
                use d = JsonDocument.Parse json
                let get (n: string) = match d.RootElement.TryGetProperty n with | true, v when v.ValueKind = JsonValueKind.String -> Some(v.GetString()) | _ -> None
                get "name", get "status"
            with :? JsonException -> None, None
        let realManifests = packManifests |> List.map manifestState |> List.choose (function Some n, s when s <> Some "planned" -> Some n | _ -> None)
        planned
        |> List.distinct
        |> List.filter (fun name ->
            match registryText with
            | Some text -> not (Regex.IsMatch(text, @"(?<![A-Za-z0-9_$])" + Regex.Escape name + @"(?![A-Za-z0-9_$])"))
            | None -> not (List.contains name realManifests))

    let problem (name: string) : string =
        $"component {name} was planned (a draft from a mockup) and is still not built: make the real component, register it in the app's ui-contract registry (or replace its draft manifest in ui/pack/components/), then it passes"
