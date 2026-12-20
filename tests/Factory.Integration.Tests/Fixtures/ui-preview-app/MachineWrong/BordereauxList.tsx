import { useEffect, useState } from "react";
import { createMachine } from "xstate";
import { useMachine } from "@xstate/react";

// The same page with a wrong transition: filling the Cedant filter goes nowhere, so the screen never reaches "filtered".
const machine = createMachine({
  id: "bordereaux",
  initial: "ready",
  states: { ready: { on: { FILL_CEDANT: "ready" } }, filtered: { on: { CLEAR: "ready" } } },
});

export function BordereauxList() {
  const [rows, setRows] = useState<{ Cedant: string }[] | null>(null);
  const [cedant, setCedant] = useState("");
  const [state, send] = useMachine(machine);
  useEffect(() => { fetch("/api/bordereaux").then((r) => r.json()).then(setRows, () => setRows([])); }, []);
  const shown = (rows ?? []).filter((r) => !state.matches("filtered") || r.Cedant === cedant);
  return (
    <main>
      <h1>Bordereaux</h1>
      <label>Cedant <select value={cedant} onChange={(e) => { setCedant(e.target.value); send({ type: "FILL_CEDANT" }); }}>
        <option value="">All</option><option>Atlantic Mutual Re</option><option>Nordic Marine</option>
      </select></label>
      {rows === null ? <p>Loading</p> : <ul>{shown.map((r, i) => <li key={i}>{r.Cedant}</li>)}</ul>}
    </main>
  );
}
