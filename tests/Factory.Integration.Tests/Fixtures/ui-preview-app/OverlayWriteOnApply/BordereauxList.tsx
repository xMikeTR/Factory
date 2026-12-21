import { useEffect, useRef, useState } from "react";
import { createMachine } from "xstate";
import { useMachine } from "@xstate/react";
import fixture from "../overlay-machine.json";

// WRONG: Apply writes immediately instead of staging.
// A page with a menu (anchored) that replaces itself with a bulk dialog (modal), built the way the brief says: ONE machine for the page and
// its overlays, rendered from the overlay region. Staging only changes the machine; nothing is written. Unsaved warns on leaving.
const machine = createMachine(fixture.machine as any);

export function BordereauxList() {
  const [rows, setRows] = useState<{ Cedant: string }[] | null>(null);
  const [state, send] = useMachine(machine);
  const menu = state.matches({ overlay: "bordereaux-menu/open" });
  const bulk = state.matches({ overlay: "bordereaux-bulk/editing" });
  const filtered = state.matches({ page: "filtered" });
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
          <button onClick={() => { fetch("/api/bordereaux/stage", { method: "POST" }).catch(() => {}); send({ type: "bordereaux-bulk/CLICK_APPLY" }); }}>Apply</button>
          <button onClick={() => send({ type: "bordereaux-bulk/CLICK_CANCEL" })}>Cancel</button>
        </div>
      )}
      {rows === null ? <p>Loading</p> : <ul>{shown.map((r, i) => <li key={i}>{r.Cedant}</li>)}</ul>}
    </main>
  );
}
