/**
 * The pure half of the mockup page (preview/mockup-page.tsx): what to accept from designc and what to send back.
 * No DOM, no React, so it runs under plain Vitest in node (mockup-logic.test.ts).
 *
 *   designc -> page  {type:'designc-mockup', spec, state, mode, selected?, revision?}   mode: 'use' | 'select'; selected: placement ids to keep outlined
 *   page -> designc  {type:'mockup-select', id, slot, component, role, name}   (select mode: a click on a placement)
 *   page -> designc  {type:'mockup-state', to}                                  (use mode: a click that a transition names)
 *
 *   page -> designc  {type:'mockup-rendered', revision, state}                  (after React commits a revisioned snapshot)
 * Revisioned interactions carry the revision of the committed snapshot. Older parents can omit it.
 *
 * designc frames this page from a sandbox, so the page's parent has an opaque origin ("null"): trust `source`, never `origin`.
 */
export type Spec = {
  screen: string; template: string; data: Record<string, any>;
  slots: Record<string, { id?: string; component: string; props?: Record<string, unknown>; locator?: { role?: string; name?: string } }[]>;
  states?: Record<string, { initial?: boolean }>;
  transitions?: { from: string; to: string; on?: { click?: { role?: string; name?: string } } }[];
};
export type Incoming = { spec: Spec; state: string | null; mode: "use" | "select"; selected: string[]; revision?: number };
export type Selected = { type: "mockup-select"; id: string; slot: string; component: string; role: string | null; name: string | null };

const isMap = (v: unknown): v is Record<string, any> => v !== null && typeof v === "object" && !Array.isArray(v);

/** A message from designc, or null (wrong sender, wrong type, malformed spec). */
export function readMessage(e: { source: unknown; data: unknown }, parent: unknown): Incoming | null {
  if (e.source !== parent || !isMap(e.data) || e.data.type !== "designc-mockup") return null;
  const { spec, state, mode, selected, revision } = e.data;
  if (revision !== undefined && (!Number.isSafeInteger(revision) || revision <= 0)) return null;
  if (!isMap(spec) || typeof spec.template !== "string" || !isMap(spec.slots) || !isMap(spec.data ?? {})) return null;
  return { spec: { ...spec, data: spec.data ?? {} } as Spec, state: typeof state === "string" ? state : null, mode: mode === "select" ? "select" : "use", ...(revision === undefined ? {} : { revision }), selected: Array.isArray(selected) ? selected.filter((x): x is string => typeof x === "string") : [] };
}

/** The placement a data-ui-id names: its slot, component and the locator's role and name. */
export function placementOf(spec: Spec, id: string): Selected | null {
  for (const [slot, list] of Object.entries(spec.slots ?? {}))
    for (const pl of Array.isArray(list) ? list : [])
      if (isMap(pl) && pl.id === id)
        return { type: "mockup-select", id, slot, component: String(pl.component ?? ""), role: pl.locator?.role ?? null, name: pl.locator?.name ?? null };
  return null;
}

/** The state a click on this placement leads to from `state`, or null (same rule as designc's plain page: the transition's click names the placement's role and name). */
export function transitionFor(spec: Spec, state: string | null, id: string): string | null {
  const pl = placementOf(spec, id);
  if (!pl || !pl.role) return null;
  const cur = state ?? Object.entries(spec.states ?? {}).find(([, s]) => s?.initial)?.[0] ?? null;
  const t = (spec.transitions ?? []).find((x) => x.from === cur && x.on?.click?.role === pl.role && x.on?.click?.name === pl.name);
  return t ? t.to : null;
}

/** What a click on placement `id` sends up: a select message, a state change, or nothing. */
export function replyFor(msg: Incoming, id: string | null): (Selected | { type: "mockup-state"; to: string }) & { revision?: number } | null {
  if (!id) return null;
  let reply: Selected | { type: "mockup-state"; to: string } | null;
  if (msg.mode === "select") reply = placementOf(msg.spec, id);
  else {
    const to = transitionFor(msg.spec, msg.state, id);
    reply = to ? { type: "mockup-state", to } : null;
  }
  return reply && msg.revision !== undefined ? { ...reply, revision: msg.revision } : reply;
}

/** Never let an older snapshot overtake the current one. Same-revision mode/selection changes are allowed. */
export function acceptsMessage(current: Incoming | null, next: Incoming): boolean {
  return current?.revision === undefined || (next.revision !== undefined && next.revision >= current.revision);
}

/** Page calls this only after a commit. A legacy parent gets no new message. */
export function renderedReply(msg: Incoming) {
  return msg.revision === undefined ? null : { type: "mockup-rendered", revision: msg.revision, state: msg.state };
}

/** CSS that outlines the selected placements (ids escaped by `esc`, CSS.escape in the page). */
export const selectedCss = (ids: string[], esc: (s: string) => string) =>
  ids.map((id) => `[data-ui-id="${esc(id)}"]`).join(",") + (ids.length ? "{outline:2px solid #0969da;outline-offset:1px;background-color:rgba(9,105,218,.08)}" : "");
