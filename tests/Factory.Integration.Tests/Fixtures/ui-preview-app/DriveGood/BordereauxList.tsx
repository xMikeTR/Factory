import { useEffect, useState } from "react";

// A page that saves: Save sends a write; while it is out the page says so, and when it fails the page shows the error and keeps its list.
export function BordereauxList() {
  const [rows, setRows] = useState<{ Cedant: string }[] | null>(null);
  const [saving, setSaving] = useState(false);
  const [error, setError] = useState<string | null>(null);
  useEffect(() => { fetch("/api/bordereaux").then((r) => r.json()).then(setRows, () => setRows([])); }, []);
  const save = async () => {
    setSaving(true);
    setError(null);
    const res = await fetch("/api/bordereaux", { method: "POST", body: "{}" });
    setSaving(false);
    if (!res.ok) setError("Save failed. Your changes are still here");
  };
  return (
    <main>
      <h1>Bordereaux</h1>
      <button onClick={save}>Save</button>
      {saving ? <p>Saving</p> : null}
      {error ? <p role="alert">{error}</p> : null}
      {rows === null ? <p>Loading</p> : <ul>{rows.map((r, i) => <li key={i}>{r.Cedant}</li>)}</ul>}
    </main>
  );
}
