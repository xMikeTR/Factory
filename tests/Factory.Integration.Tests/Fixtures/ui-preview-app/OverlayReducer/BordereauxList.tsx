import { useEffect, useReducer, useRef, useState } from "react";

// The same page as OverlayGood, for a repo that has no XState: the machine in the brief is the description, built here with `useReducer`
// (ONE state owner for the page and its overlays). Nothing in this file imports xstate or @xstate/react.

type Page = "ready" | "filtered";
type Overlay = "closed" | "menu" | "bulk";
type State = { page: Page; overlay: Overlay };
type Event =
  | "CLICK_MANAGE" | "CLICK_REVERT" | "DISMISS"
  | "bordereaux-menu/CLICK_STAGE" | "bordereaux-menu/CLICK_BULK"
  | "bordereaux-bulk/CLICK_APPLY" | "bordereaux-bulk/CLICK_CANCEL";

function step(s: State, type: Event): State {
  switch (type) {
    case "CLICK_MANAGE": return s.overlay === "closed" ? { ...s, overlay: "menu" } : s;
    case "CLICK_REVERT": return s.page === "filtered" ? { ...s, page: "ready" } : s;
    case "DISMISS": return { ...s, overlay: "closed" };
    case "bordereaux-menu/CLICK_STAGE": return s.overlay === "menu" ? { page: "filtered", overlay: "closed" } : s;
    case "bordereaux-menu/CLICK_BULK": return s.overlay === "menu" ? { ...s, overlay: "bulk" } : s;
    case "bordereaux-bulk/CLICK_APPLY": return s.overlay === "bulk" ? { page: "filtered", overlay: "closed" } : s;
    case "bordereaux-bulk/CLICK_CANCEL": return s.overlay === "bulk" ? { ...s, overlay: "closed" } : s;
  }
}

export function BordereauxList() {
  const [rows, setRows] = useState<{ Cedant: string }[] | null>(null);
  const [state, dispatch] = useReducer(step, { page: "ready", overlay: "closed" } as State);
  const send = (e: { type: Event }) => dispatch(e.type);
  const menu = state.overlay === "menu";
  const bulk = state.overlay === "bulk";
  const filtered = state.page === "filtered";
  const menuRef = useRef<HTMLDivElement>(null);
  const dialogRef = useRef<HTMLDivElement>(null);
  useEffect(() => { fetch("/api/bordereaux").then((r) => r.json()).then(setRows, () => setRows([])); }, []);

  // unsaved: warn while the page is in the filtered state, and only then
  useEffect(() => {
    if (!filtered) return;
    const warn = (e: BeforeUnloadEvent) => { e.preventDefault(); e.returnValue = ""; };
    window.addEventListener("beforeunload", warn);
    return () => window.removeEventListener("beforeunload", warn);
  }, [filtered]);

  // anchored: a click outside closes it, nothing changes
  useEffect(() => {
    if (!menu) return;
    const outside = (e: MouseEvent) => { if (menuRef.current && !menuRef.current.contains(e.target as Node)) send({ type: "DISMISS" }); };
    document.addEventListener("mousedown", outside);
    return () => document.removeEventListener("mousedown", outside);
  }, [menu]);

  // modal: focus moves inside and is held; Escape closes, nothing changes
  useEffect(() => { if (bulk) dialogRef.current?.querySelector("button")?.focus(); }, [bulk]);
  const dialogKeys = (e: React.KeyboardEvent) => {
    if (e.key === "Escape") { e.preventDefault(); send({ type: "DISMISS" }); return; }
    if (e.key !== "Tab") return;
    const items = Array.from(dialogRef.current!.querySelectorAll("button")) as HTMLElement[];
    const at = items.indexOf(document.activeElement as HTMLElement);
    const next = e.shiftKey ? (at <= 0 ? items.length - 1 : at - 1) : (at === items.length - 1 ? 0 : at + 1);
    e.preventDefault();
    items[next].focus();
  };

  const shown = (rows ?? []).filter((r) => !filtered || r.Cedant === "Nordic Marine");
  return (
    <main>
      <h1>Bordereaux</h1>
      <label>Cedant <select value={filtered ? "Nordic Marine" : ""} onChange={() => {}}>
        <option value="">All</option><option>Atlantic Mutual Re</option><option>Nordic Marine</option>
      </select></label>
      <button onClick={() => send({ type: "CLICK_MANAGE" })}>Manage</button>
      {filtered && <button onClick={() => send({ type: "CLICK_REVERT" })}>Revert</button>}
      {menu && (
        <div role="menu" ref={menuRef}>
          <button onClick={() => send({ type: "bordereaux-menu/CLICK_STAGE" })}>Stage Nordic</button>
          <button onClick={() => send({ type: "bordereaux-menu/CLICK_BULK" })}>Bulk filter</button>
        </div>
      )}
      {bulk && (
        <div role="dialog" aria-modal="true" aria-label="Bulk filter" ref={dialogRef} onKeyDown={dialogKeys}>
          <button onClick={() => send({ type: "bordereaux-bulk/CLICK_APPLY" })}>Apply</button>
          <button onClick={() => send({ type: "bordereaux-bulk/CLICK_CANCEL" })}>Cancel</button>
        </div>
      )}
      {rows === null ? <p>Loading</p> : <ul>{shown.map((r, i) => <li key={i}>{r.Cedant}</li>)}</ul>}
    </main>
  );
}
