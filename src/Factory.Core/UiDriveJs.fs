namespace Factory.Core

open System

/// The TypeScript the generated page, path and holdout tests share when they drive a page: how a control is acted on, and how the data of a popup the
/// page hosts is served. One text, written into every file that drives, so a fix here reaches all of them.
[<RequireQualifiedAccess>]
module UiDriveJs =
    let private actText = """const act = async (on: On) => {
  const verb = "click" in on ? "click" : "fill" in on ? "fill" : "select";
  const { role, name, value } = (on as any)[verb] as { role: string; name: string; value?: string };
  const target = page.getByRole(role as any, { name });
  if (verb === "click") { await target.click(); return; }
  // A list control takes a real option: the scenario's own value when the step has one, else the last option that is neither empty nor disabled.
  // The list may still be loading, so it waits; a list that never offers one is could_not_run, not a pick of nothing. Anything else is typed into.
  if (role === "combobox" || role === "listbox" || verb === "select") {
    let chosen: string | undefined;
    for (const end = Date.now() + 5000; chosen === undefined && Date.now() < end; ) {
      let options: HTMLOptionElement[] = [];
      try { options = Array.from((target.element() as HTMLSelectElement).options ?? []); } catch { /* the control is not there yet */ }
      const usable = options.filter((o) => !o.disabled && o.value !== "");
      chosen = ((value === undefined ? undefined : usable.find((o) => o.value === value || o.label === value)) ?? usable[usable.length - 1])?.value;
      if (chosen === undefined) await new Promise((r) => setTimeout(r, 50));
    }
    if (chosen === undefined) throw new Error(`could_not_run: '${name}' offered no option to choose within 5s (its list did not load, or holds only an empty or disabled option)`);
    await target.selectOptions(chosen);
  } else await target.fill("x");
};"""

    /// The `act` function, every line after the first indented by `indent` (the caller's placeholder sits at that indent already).
    let act (indent: string) : string = actText.Replace("\n", "\n" + indent)

    /// The popups a screen's paths open: (screen, state) for every `page|screen/state` pair, one per screen, in screen order.
    let overlays (paths: UiPath list) : (string * string) list =
        paths |> List.collect (fun p -> p.Steps |> List.collect (fun s -> [ s.From; s.To ]))
        |> List.choose (fun st ->
            match st.Split('|') with
            | [| _; o |] when o.IndexOf '/' > 0 -> Some(o.Substring(0, o.IndexOf '/'), o.Substring(o.IndexOf '/' + 1))
            | _ -> None)
        |> List.distinctBy fst |> List.sortBy fst

    let private literal (s: string) = Text.Json.JsonSerializer.Serialize(s, Text.Json.JsonSerializerOptions(Encoder = Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping))

    /// What a test that drives needs to serve the data of the popups the page hosts: the declarations (empty when the paths open none) and the
    /// handlers to add after the page's own (`, ...overlayHandlers()`, or empty). A popup whose spec the handover does not carry serves nothing.
    /// A popup state that waits on a request or failed is not the one served: its first calm state is.
    let serving (paths: UiPath list) : string * string =
        match overlays paths with
        | [] -> "", ""
        | refs ->
            let list = String.Join(", ", refs |> List.map (fun (s, st) -> $"[{literal s}, {literal st}]"))
            let decl = $"""
const overlaySpecFiles = import.meta.glob("../specs/*.json", {{ eager: true, import: "default" }}) as Record<string, any>;
const overlayHandlers = () => ([{list}] as [string, string][]).flatMap(([s, hint]) => {{
  const o = overlaySpecFiles[`../specs/${{s}}.json`];
  if (!o || o.screen === (spec as any).screen) return [];
  const calm = (k: string) => !o.states?.[k]?.pending?.length && !o.states?.[k]?.failed?.length;
  const state = o.states?.[hint] && calm(hint) ? hint : Object.keys(o.states ?? {{}}).find(calm) ?? hint;
  return handlersFor({{ ...o, data: o.data ?? {{}} }} as any, state);
}});
"""
            decl, ", ...overlayHandlers()"
