import { useState } from "react";

// Sends the request but never updates what it shows: no filtering, no Cancelled.
type Booking = { guest: string; room: string; status: string };
const START: Booking[] = [{ guest: "Ann Lee", room: "R1", status: "Open" }, { guest: "Bo Chan", room: "R2", status: "Open" }];

export function BordereauxList() {
  const [rows] = useState<Booking[]>(START);
  const [search, setSearch] = useState("");
  const [who, setWho] = useState("Ann Lee");
  const cancel = () => {
    void fetch("/bookings/cancel", { method: "POST", headers: { "content-type": "application/json" }, body: JSON.stringify({ guest: who }) });
    /* the page never updates */
  };
  const shown = rows;
  return (
    <div>
      <input type="search" aria-label="Search guests" value={search} onChange={(e) => setSearch(e.target.value)} />
      <select aria-label="Guest" value={who} onChange={(e) => setWho(e.target.value)}>{START.map((b) => <option key={b.guest}>{b.guest}</option>)}</select>
      <button onClick={cancel}>Cancel booking</button>
      <table aria-label="Bookings">
        <tbody>
          {shown.map((b) => <tr key={b.guest}><td>{b.guest}</td><td>{b.room}</td><td>{b.status}</td></tr>)}
        </tbody>
      </table>
    </div>
  );
}
