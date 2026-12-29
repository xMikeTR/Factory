/**
 * The page designc's Mockups view frames for "Real components" (set `ui.preview.url` in designc.json to this page, e.g.
 * http://localhost:5173/ui-contract/preview/mockup.html). It waits for the draft spec from its parent, draws it with SpecPreview and the
 * app's own registry, and answers with select and state messages. The message rules are in mockup-logic.ts; the dev server needs
 * `server.cors` to allow the opaque origin (README "Mockup preview page").
 */
import React, { useEffect, useLayoutEffect, useRef, useState } from "react";
import { createRoot } from "react-dom/client";
import { SpecPreview } from "./SpecPreview";
import { components, layouts } from "../registry";
import { readMessage, acceptsMessage, renderedReply, replyFor, selectedCss, type Incoming } from "./mockup-logic";

// Manifests tell SpecPreview which props are actions, nodes or icons. The app's ui-contract/manifests/*.json (none: props pass through as written).
const manifests = Object.values(import.meta.glob("../manifests/*.json", { eager: true, import: "default" })) as { name: string }[];

// The listener is installed when the module runs, before React renders: designc's relay posts once, when its frame fires `load`,
// and that can come before a component's effect has run. The latest message is kept and handed to the page when it mounts.
let latest: Incoming | null = null;
let notify: (m: Incoming) => void = () => {};
window.addEventListener("message", (e) => { const m = readMessage(e, window.parent); if (m && acceptsMessage(latest, m)) { latest = m; notify(m); } });

function Page() {
  const [msg, setMsg] = useState<Incoming | null>(latest);
  const cur = useRef<Incoming | null>(null);
  // The committed snapshot, not an incoming or speculative React render, is the one clicks belong to.
  useLayoutEffect(() => {
    cur.current = msg;
    if (!msg) return;
    const rendered = renderedReply(msg);
    if (rendered) window.parent.postMessage(rendered, "*");
  }, [msg]);
  useEffect(() => {
    notify = setMsg;
    setMsg(latest);
    const onClick = (e: MouseEvent) => {
      const m = cur.current; if (!m) return;
      const id = (e.target as Element | null)?.closest?.("[data-ui-id]")?.getAttribute("data-ui-id") ?? null;
      const reply = replyFor(m, id);
      if (m.mode === "select" || reply) { e.preventDefault(); e.stopPropagation(); }
      if (reply) window.parent.postMessage(reply, "*"); // the parent is an opaque origin; the payload holds no secrets
    };
    document.addEventListener("click", onClick, true);
    return () => { notify = () => {}; document.removeEventListener("click", onClick, true); };
  }, []);
  if (!msg) return <p style={{ font: "14px system-ui", color: "#57606a", padding: 16 }}>Waiting for designc…</p>;
  return (
    <div data-mockup-mode={msg.mode}>
      <style>{selectedCss(msg.selected, (x) => CSS.escape(x))}</style>
      <style>{`[data-mockup-mode=select] [data-ui-id]{cursor:crosshair}[data-mockup-mode=select] [data-ui-id]:hover{outline:2px solid #0969da;outline-offset:1px}`}</style>
      <SpecPreview spec={msg.spec as any} components={components as any} layouts={layouts as any} manifests={manifests as any} state={msg.state ?? undefined} />
    </div>
  );
}

createRoot(document.getElementById("root")!).render(<Page />);
